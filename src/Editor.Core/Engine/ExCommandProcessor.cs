using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Editor.Core.Buffer;
using Editor.Core.Config;
using Editor.Core.Formatting;
using Editor.Core.Lsp;
using Editor.Core.Marks;
using Editor.Core.Models;
using Editor.Core;
using Editor.Core.Registers;
using Editor.Core.Extensibility;

namespace Editor.Core.Engine;

public record ExResult(
    bool Success,
    string? Message = null,
    VimEvent? Event = null,
    bool TextModified = false,
    CursorPosition? RestoredCursor = null,
    bool BufferRestored = false)
{
    /// <summary>Where the cursor goes after the command (Vim: last changed line, line after a delete, …).</summary>
    public CursorPosition? Cursor { get; init; }

    /// <summary>More events after <see cref="Event"/>, in order (e.g. :wq = save then close).</summary>
    public IReadOnlyList<VimEvent>? Events { get; init; }

    /// <summary>Work the engine continues interactively (e.g. a :s///c confirmation session).</summary>
    public object? Continuation { get; init; }
}

public class ExCommandProcessor
{
    private readonly BufferManager _bufferManager;
    private readonly VimOptions _options;
    private readonly MarkManager _markManager;
    private readonly Dictionary<string, string> _abbreviations;
    private readonly RegisterManager? _registerManager;
    private readonly Dictionary<string, string> _normalMaps;
    private readonly Dictionary<string, string> _insertMaps;
    private readonly Dictionary<string, string> _visualMaps;
    private readonly IReadOnlyList<string> _scriptNames;
    private readonly ExCommands.LspCommands _lspCommands;
    private readonly ExCommands.FileOpsCommands _fileOpsCommands;
    private readonly ExCommands.RangeResolver _rangeResolver;
    private readonly ExCommands.SubstituteCommands _substituteCommands;
    private readonly ExCommands.ScriptingCommands _scriptingCommands;
    private readonly ExCommands.RegisterMarkCommands _registerMarkCommands;
    private readonly ExCommands.LineEditCommands _lineEditCommands;
    private readonly ExCommands.BufferWindowCommands _bufferWindowCommands;
    private readonly ExCommands.ArgListCommands _argListCommands;
    private readonly Dictionary<string, string> _variables;
    private readonly List<string> _messages = [];
    private string? _previousWorkingDirectory;
    private string? _lastShellCommand;
    private int _userCommandDepth;
    private Func<string, CursorPosition, ExResult>? _nestedExecute;
    private readonly List<string> _history = [];
    private int _historyIndex = -1;
    private readonly List<string> _searchHistory = [];
    private int _searchHistoryIndex = -1;
    private int _suppressHistory;
    private readonly EditorCommandRegistry _commandRegistry;
    private readonly IServiceProvider? _services;

    public ExCommandProcessor(BufferManager bufferManager, VimOptions options, MarkManager markManager,
        Dictionary<string, string>? abbreviations = null, RegisterManager? registerManager = null,
        Dictionary<string, string>? normalMaps = null, Dictionary<string, string>? insertMaps = null,
        Dictionary<string, string>? visualMaps = null, Dictionary<string, string>? variables = null,
        IReadOnlyList<string>? scriptNames = null,
        Dictionary<string, VimFunctionDefinition>? functions = null,
        ILspServerAdmin? lspServerAdmin = null, FormatterRegistry? formatterRegistry = null,
        EditorCommandRegistry? commandRegistry = null,
        IServiceProvider? services = null)
    {
        _bufferManager = bufferManager;
        _options = options;
        _markManager = markManager;
        _abbreviations = abbreviations ?? [];
        _registerManager = registerManager;
        _normalMaps = normalMaps ?? [];
        _insertMaps = insertMaps ?? [];
        _visualMaps = visualMaps ?? [];
        _scriptNames = scriptNames ?? [];
        _lspCommands = new ExCommands.LspCommands(
            lspServerAdmin,
            formatterRegistry ?? new FormatterRegistry());
        _rangeResolver = new ExCommands.RangeResolver(markManager, () => bufferManager.Current.Text, options,
            () => _searchHistory.Count > 0 ? _searchHistory[0] : "", () => _substituteCommands!.LastPattern);
        _fileOpsCommands = new ExCommands.FileOpsCommands(bufferManager, options, _rangeResolver,
            () => Workbench, () => EffectiveWorkingDirectory);
        _substituteCommands = new ExCommands.SubstituteCommands(bufferManager, options, _rangeResolver,
            () => _searchHistory.Count > 0 ? _searchHistory[0] : "", AddSearchHistory);
        _variables = variables ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _scriptingCommands = new ExCommands.ScriptingCommands(bufferManager,
            _variables,
            functions ?? new Dictionary<string, VimFunctionDefinition>(StringComparer.OrdinalIgnoreCase),
            (c, p) => (NestedExecute ?? Execute)(c, p), (c, p) => (NestedExecute ?? ExecuteNoHistory)(c, p));
        _substituteCommands.Evaluate = expr => _scriptingCommands.Evaluate(expr);
        _registerMarkCommands = new ExCommands.RegisterMarkCommands(bufferManager, markManager, registerManager, _rangeResolver);
        _lineEditCommands = new ExCommands.LineEditCommands(bufferManager, options, markManager, registerManager, _rangeResolver);
        _bufferWindowCommands = new ExCommands.BufferWindowCommands(bufferManager, () => Workbench);
        _argListCommands = new ExCommands.ArgListCommands(bufferManager, () => Workbench, () => EffectiveWorkingDirectory);
        _commandRegistry = commandRegistry ?? new EditorCommandRegistry();
        _services = services;
    }

    public string? LastCommand => _history.Count > 0 ? _history[0] : null;
    public IReadOnlyList<string> CommandHistory => _history.AsReadOnly();
    public IReadOnlyList<string> SearchHistory  => _searchHistory.AsReadOnly();
    public EditorCommandRegistry CommandRegistry => _commandRegistry;

    /// <summary>
    /// Runs one Ex line with everything the engine adds (:normal, config commands, | splitting).
    /// The engine sets it; :g, :execute, :bufdo, user commands and | sequences go through it.
    /// </summary>
    public Func<string, CursorPosition, ExResult>? NestedExecute
    {
        get => _nestedExecute;
        set
        {
            _nestedExecute = value;
            _substituteCommands.NestedExecute = value;
        }
    }

    /// <summary>The host's buffer list (Loomo: its editor tabs). Null = the engine's own buffers.</summary>
    public IEditorWorkbench? Workbench { get; set; }

    /// <summary>
    /// :cd / :pwd — the editor's working directory (base for relative paths in :e :w :r :args :!).
    /// Null until set: then the folder of the current file, else the process directory. The process
    /// directory itself is never changed.
    /// </summary>
    public string? WorkingDirectory { get; set; }

    public string? EffectiveWorkingDirectory =>
        WorkingDirectory
        ?? (_bufferManager.Current.FilePath is { } fp ? Path.GetDirectoryName(fp) : null);

    /// <summary>:highlight overrides. The engine passes the config's table.</summary>
    public HighlightTable Highlights { get; set; } = new();

    /// <summary>:command definitions. The engine passes the config's table.</summary>
    public ExCommands.UserCommands UserCommands { get; set; } = new();

    /// <summary>Current file type for ":set ft?" (the host's syntax language).</summary>
    public Func<string?>? FileTypeProvider { get; set; }

    /// <summary>The last :s pattern (for the \&amp; address).</summary>
    public string LastSubstitutePattern => _substituteCommands.LastPattern;

    public ExCommands.ArgListCommands ArgList => _argListCommands;

    /// <summary>Messages shown so far (:messages). The engine adds every status message.</summary>
    public IReadOnlyList<string> MessageHistory => _messages;

    public void AddMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        _messages.Add(message);
        if (_messages.Count > 200) _messages.RemoveAt(0);
    }

    /// <summary>
    /// Executes a host-registered command, including asynchronous registrations, from a raw Ex line.
    /// Range and command parsing is identical to <see cref="Execute"/>; built-in or unknown commands return null.
    /// </summary>
    public ValueTask<EditorCommandResult?> ExecuteExtensionAsync(string rawCommand, CursorPosition cursor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rawCommand);
        var (command, range) = ParseExtensionCommand(rawCommand);
        if (command.Length == 0) return ValueTask.FromResult<EditorCommandResult?>(null);
        return _commandRegistry.ExecuteParsedAsync(command, rawCommand, range, cursor, _services, cancellationToken);
    }

    public IReadOnlyDictionary<int, string> GetSubstitutePreview(string cmdLine, CursorPosition cursor)
    {
        var empty = new Dictionary<int, string>();
        if (!_options.IncCommand)
            return empty;

        var (_, stripped) = ExCommands.ExCommandLine.ParseModifiers(cmdLine.Trim());
        if (string.IsNullOrEmpty(stripped))
            return empty;

        TryScanRangePrefix(stripped, out var range, out var cmdStart);
        var cmd = stripped[cmdStart..].Trim();
        if (!ExCommands.SubstituteCommands.TryParseSubstitute(cmd, out var spec, out _) || spec?.Replacement == null)
            return empty;

        string pattern = string.IsNullOrEmpty(spec.Pattern) ? (_searchHistory.Count > 0 ? _searchHistory[0] : "") : spec.Pattern;
        if (string.IsNullOrEmpty(pattern))
            return empty;

        bool global = spec.Flags.Contains('g');
        bool ignoreCase = spec.Flags.Contains('i') || (!spec.Flags.Contains('I') && _options.IgnoreCase);
        var regex = ExCommands.RangeResolver.TryBuildRegex(pattern, ignoreCase, out _, _options.SmartCase && !spec.Flags.Contains('i'));
        if (regex == null)
            return empty;
        var replacement = new ExCommands.VimReplacement(spec.Replacement, _substituteCommands.LastReplacement);

        var buf = _bufferManager.Current.Text;
        if (!_rangeResolver.TryResolve(range, cursor, out var startLine, out var endLine, out _, out _))
            return empty;

        var preview = new Dictionary<int, string>();
        for (int l = startLine; l <= endLine && l < buf.LineCount; l++)
        {
            var line = buf.GetLine(l);
            int hits = 0;
            var newLine = regex.Replace(line, m => { hits++; return replacement.Expand(m); }, global ? -1 : 1);
            if (hits > 0 && newLine != line)
                preview[l] = newLine;
        }

        return preview;
    }

    public void LoadHistory(IReadOnlyList<string> cmdHistory, IReadOnlyList<string> searchHistory)
    {
        _history.Clear();
        _history.AddRange(cmdHistory.Take(_options.History));
        _historyIndex = -1;

        _searchHistory.Clear();
        _searchHistory.AddRange(searchHistory.Take(_options.History));
        _searchHistoryIndex = -1;
    }

    // ── shared history helpers ──────────────────────────────────────────────

    private void AddToHistory(List<string> list, ref int index, string entry)
    {
        if (!string.IsNullOrWhiteSpace(entry))
        {
            list.Remove(entry);
            list.Insert(0, entry);
            if (list.Count > _options.History)
                list.RemoveAt(list.Count - 1);
        }
        index = -1;
    }

    private static string? HistoryNavigatePrev(List<string> list, ref int index)
    {
        if (list.Count == 0) return null;
        index = Math.Min(index + 1, list.Count - 1);
        return list[index];
    }

    private static string? HistoryNavigateNext(List<string> list, ref int index)
    {
        if (index <= 0) { index = -1; return ""; }
        return list[--index];
    }

    private static bool TryParseTerminalNumber(string text, out int terminalNumber)
    {
        terminalNumber = 0;
        if (string.IsNullOrEmpty(text) || text.Any(ch => ch < '0' || ch > '9'))
            return false;

        return int.TryParse(text, out terminalNumber) && terminalNumber > 0;
    }

    // ── command history ─────────────────────────────────────────────────────

    public void AddHistory(string cmd) => AddToHistory(_history, ref _historyIndex, cmd);
    public void ResetHistoryIndex() => _historyIndex = -1;
    public string? HistoryPrev() => HistoryNavigatePrev(_history, ref _historyIndex);
    public string? HistoryNext() => HistoryNavigateNext(_history, ref _historyIndex);

    // ── search history ──────────────────────────────────────────────────────

    public void AddSearchHistory(string pattern) => AddToHistory(_searchHistory, ref _searchHistoryIndex, pattern);
    public void ResetSearchHistoryIndex() => _searchHistoryIndex = -1;
    public string? SearchHistoryPrev() => HistoryNavigatePrev(_searchHistory, ref _searchHistoryIndex);
    public string? SearchHistoryNext() => HistoryNavigateNext(_searchHistory, ref _searchHistoryIndex);

    public ExResult Execute(string cmdLine, CursorPosition cursor)
    {
        if (_suppressHistory == 0)
            AddHistory(cmdLine);

        // :cmd1 | cmd2 — 順に実行する（:g :normal :! などは | まで引数として食う）
        var parts = ExCommands.ExCommandLine.SplitBar(cmdLine);
        if (parts.Count > 1)
            return ExecuteSequence(parts, cursor);
        return ExecuteSingle(cmdLine, cursor);
    }

    private ExResult ExecuteSequence(IReadOnlyList<string> parts, CursorPosition cursor)
    {
        var events = new List<VimEvent>();
        string? message = null;
        bool modified = false;
        CursorPosition? finalCursor = null;
        var run = NestedExecute ?? ExecuteNoHistory;
        foreach (var part in parts)
        {
            if (part.Trim().Length == 0) continue;
            var res = run(part, finalCursor ?? cursor);
            if (res.Event != null) events.Add(res.Event);
            if (res.Events != null) events.AddRange(res.Events);
            modified |= res.TextModified;
            if (res.Cursor != null) finalCursor = res.Cursor;
            if (res.Message != null) message = res.Message;
            if (!res.Success)
                return new ExResult(false, res.Message, TextModified: modified) { Events = events, Cursor = finalCursor };
        }
        return new ExResult(true, message, TextModified: modified) { Events = events, Cursor = finalCursor };
    }

    private ExResult ExecuteSingle(string cmdLine, CursorPosition cursor)
    {
        var rawCommand = cmdLine;
        var (modifiers, stripped) = ExCommands.ExCommandLine.ParseModifiers(cmdLine.Trim());
        var cmd = stripped.Trim();
        if (string.IsNullOrEmpty(cmd) || cmd.StartsWith('"')) return new ExResult(true);

        // Range prefix: %, number, ., $, a mark ('x), /pat/, ?pat?, \/ \? \&, +N -N, joined by , or ;
        var parsed = ParseExtensionCommand(cmd);
        cmd = parsed.Command;
        var range = parsed.Range;

        // :行番号（:5・:$・:.+3・:'a・:/foo/）——範囲だけでコマンドが無いのは、その行（範囲の最後の行）へ移ること。
        // 範囲の外（:999）は最後の行へ寄せる（Vim と同じ）。マークが無い・見つからないはエラー。
        if (cmd.Length == 0 && range.Length > 0)
        {
            if (!_rangeResolver.TryResolve(range, cursor, out _, out var target, out var gotoError, out _, clamp: true))
                return new ExResult(false, gotoError);
            var line = _bufferManager.Current.Text.GetLine(target);
            return new ExResult(true, null, new CursorMovedEvent(new CursorPosition(target, ExCommands.SubstituteCommands.FirstNonBlank(line))));
        }

        // :command / :delcommand / :comclear
        if (IsCommandDefinition(cmd) && UserCommands.TryHandleDefinition(cmd, out var defineResult))
            return defineResult;

        // :q :wq :x :qa :wqa :w :wa :up :sav :r :e :ene :f :close — see ExCommands/FileOpsCommands.cs
        if (_fileOpsCommands.TryHandle(cmd, range, cursor, out var fileOpsResult))
            return fileOpsResult;

        // :setf[iletype] {type}  :set ft={type}  :filetype …
        if (TryHandleFileType(cmd, out var fileTypeResult))
            return fileTypeResult;

        // :set
        if (cmd.StartsWith("set ") || cmd == "set")
        {
            if (cmd == "set") return new ExResult(true, "Options: (use :set option)");
            var opt = cmd[4..].Trim();
            var err = _options.Apply(opt);
            // Sync fileformat/fileencoding options to the current buffer so Save() uses them —
            // only when one of those was set. Syncing on every :set (e.g. ":set number") copied a
            // stale option value (left over from another buffer) onto this buffer's format, which
            // now also marks the buffer modified (IsFileFormatChanged).
            var name = opt.Split('=', 2)[0].Trim();
            if (name is "fileformat" or "ff" or "fileencoding" or "fenc")
            {
                _bufferManager.Current.FileFormat   = _options.FileFormat;
                _bufferManager.Current.FileEncoding = _options.FileEncoding;
            }
            return err == null ? new ExResult(true) : new ExResult(false, err);
        }

        // :colorscheme
        if (cmd.StartsWith("colorscheme ") || cmd.StartsWith("colo "))
        {
            var parts = cmd.Split(' ', 2);
            if (parts.Length > 1) _options.ColorScheme = parts[1].Trim();
            return new ExResult(true, $"colorscheme: {_options.ColorScheme}");
        }

        // :syntax
        if (cmd.StartsWith("syntax "))
        {
            _options.Syntax = cmd[7..].Trim().Equals("on", StringComparison.OrdinalIgnoreCase);
            return new ExResult(true);
        }

        // :hi[ghlight]
        var hi = Regex.Match(cmd, @"^hi(?:g|gh|ghl|ghli|ghlig|ghligh|ghlight)?(?<bang>!)?(?:\s+(?<args>.*))?$");
        if (hi.Success)
        {
            var listing = Highlights.Execute(hi.Groups["args"].Value, hi.Groups["bang"].Success, out var hiError, out var changed);
            if (hiError != null) return new ExResult(false, hiError);
            return new ExResult(true, listing, changed != null ? new HighlightChangedEvent(changed) : null);
        }

        // :ls :b :bn :bp :bf :bl :bd :badd :only :wincmd :resize — see ExCommands/BufferWindowCommands.cs
        if (_bufferWindowCommands.TryHandle(cmd, range, modifiers.Vertical, out var bufferResult))
            return bufferResult;

        // :args :next :prev :first :last :argadd :argdelete :argdo — see ExCommands/ArgListCommands.cs
        if (_argListCommands.TryHandle(cmd, range, sub => (NestedExecute ?? ExecuteNoHistory)(sub, CursorPosition.Zero), out var argResult))
            return argResult;

        // :nmap :imap :vmap :nnoremap :inoremap :vnoremap (with args — silently accept, already handled by VimConfig)
        if (cmd.StartsWith("nmap ") || cmd.StartsWith("nnoremap ") ||
            cmd.StartsWith("imap ") || cmd.StartsWith("inoremap ") ||
            cmd.StartsWith("vmap ") || cmd.StartsWith("vnoremap "))
        {
            return new ExResult(true, "Key mapping registered");
        }

        // :map/:nmap/:imap/:vmap with no args — list mappings (skip empty sections)
        if (cmd == "map")
        {
            var sections = new[] { ("n", _normalMaps), ("i", _insertMaps), ("v", _visualMaps) };
            var parts = sections.Where(s => s.Item2.Count > 0).Select(s => BuildMapListing(s.Item1, s.Item2));
            return new ExResult(true, string.Join('\n', parts) is { Length: > 0 } msg ? msg : "(no mappings)");
        }
        if (cmd == "nmap") return new ExResult(true, BuildMapListing("n", _normalMaps));
        if (cmd == "imap") return new ExResult(true, BuildMapListing("i", _insertMaps));
        if (cmd == "vmap") return new ExResult(true, BuildMapListing("v", _visualMaps));

        // :unmap {lhs} — remove from all modes
        if (cmd.StartsWith("unmap "))
        {
            var lhs = GetCommandArg(cmd);
            _normalMaps.Remove(lhs);
            _insertMaps.Remove(lhs);
            _visualMaps.Remove(lhs);
            return new ExResult(true);
        }

        // :nunmap/:iunmap/:vunmap {lhs} — mode-specific removal
        if (cmd.StartsWith("nunmap ")) { _normalMaps.Remove(GetCommandArg(cmd)); return new ExResult(true); }
        if (cmd.StartsWith("iunmap ")) { _insertMaps.Remove(GetCommandArg(cmd)); return new ExResult(true); }
        if (cmd.StartsWith("vunmap ")) { _visualMaps.Remove(GetCommandArg(cmd)); return new ExResult(true); }

        // :tabnew :tabedit :tabe
        if (cmd == "tabnew" || cmd.StartsWith("tabnew ") ||
            cmd == "tabedit" || cmd.StartsWith("tabedit ") ||
            cmd == "tabe" || cmd.StartsWith("tabe "))
        {
            var path = cmd.StartsWith("tabnew ", StringComparison.Ordinal)
                ? cmd[7..].Trim()
                : cmd.StartsWith("tabedit ", StringComparison.Ordinal)
                    ? cmd[8..].Trim()
                    : cmd.StartsWith("tabe ", StringComparison.Ordinal)
                        ? cmd[5..].Trim()
                        : null;
            if (string.IsNullOrWhiteSpace(path)) path = null;
            return new ExResult(true, null, new NewTabRequestedEvent(path));
        }
        if (cmd is "tabn" or "tabnext")
            return new ExResult(true, null, new NextTabRequestedEvent());
        if (cmd is "tabp" or "tabprev" or "tabprevious" or "tabN" or "tabNext")
            return new ExResult(true, null, new PrevTabRequestedEvent());
        if (cmd is "tabc" or "tabclose")
            return new ExResult(true, null, new CloseTabRequestedEvent(false));
        if (cmd is "tabc!" or "tabclose!")
            return new ExResult(true, null, new CloseTabRequestedEvent(true));

        // :Format/:Rename/:Symbols/:CallHierarchy/:TypeHierarchy — see ExCommands/LspCommands.cs
        (int Start, int End)? formatRange = null;
        if (range.Length > 0 && cmd is "Format" or "format")
        {
            if (!_rangeResolver.TryResolve(range, cursor, out var fmtStart, out var fmtEnd, out var fmtError, out _))
                return new ExResult(false, fmtError);
            formatRange = (fmtStart, fmtEnd);
        }
        if (_lspCommands.TryHandle(cmd, out var lspSimpleResult, formatRange))
            return lspSimpleResult;

        // :JumpWord / :JumpSelect / :JumpLine と、.vimrc の :vsc ツール.InvokePeasyMotion* — see ExCommands/JumpCommands.cs
        if (ExCommands.JumpCommands.TryHandle(cmd, out var jumpResult))
            return jumpResult;

        // :Git* commands — see ExCommands/GitCommands.cs
        if (ExCommands.GitCommands.TryHandle(cmd, out var gitResult))
            return gitResult;

        // Quickfix commands
        if (cmd is "copen" or "cope" or "clist" or "cl" or "cw" or "cwindow")
            return new ExResult(true, null, new QuickfixOpenRequestedEvent());
        if (cmd is "cclose" or "ccl")
            return new ExResult(true, null, new QuickfixCloseRequestedEvent());
        if (TryParseQuickfixNav(cmd, "cn", "cnext", out var cnCount))
            return new ExResult(true, null, new QuickfixNextEvent(ApplyRangeCount(range, cnCount)));
        if (TryParseQuickfixNav(cmd, "cp", "cprev", out var cpCount) ||
            TryParseQuickfixNav(cmd, "cp", "cprevious", out cpCount) ||
            TryParseQuickfixNav(cmd, "cN", "cNext", out cpCount))
            return new ExResult(true, null, new QuickfixPrevEvent(ApplyRangeCount(range, cpCount)));
        if (TryParseQuickfixGoto(cmd, range, out var ccIndex))
            return new ExResult(true, null, new QuickfixGotoEvent(ccIndex));

        // Location list commands
        if (cmd is "lopen" or "lope" or "llist" or "lli" or "lw" or "lwindow")
            return new ExResult(true, null, new LocationListOpenRequestedEvent());
        if (cmd is "lclose" or "lcl")
            return new ExResult(true, null, new LocationListCloseRequestedEvent());
        if (TryParseQuickfixNav(cmd, "lne", "lnext", out var lnCount) || TryParseQuickfixNav(cmd, "ln", "lnext", out lnCount))
            return new ExResult(true, null, new LocationListNextEvent(ApplyRangeCount(range, lnCount)));
        if (TryParseQuickfixNav(cmd, "lp", "lprev", out var lpCount) ||
            TryParseQuickfixNav(cmd, "lp", "lprevious", out lpCount) ||
            TryParseQuickfixNav(cmd, "lN", "lNext", out lpCount))
            return new ExResult(true, null, new LocationListPrevEvent(ApplyRangeCount(range, lpCount)));
        if (TryParseLocationListGoto(cmd, range, out var llIndex))
            return new ExResult(true, null, new LocationListGotoEvent(llIndex));

        // :cfirst :clast :cnfile :cpfile :colder :cnewer :cdo :cfdo（l 版も）、:lvimgrep — see ExCommands/ListCommands.cs
        if (ExCommands.ListCommands.TryHandle(cmd, range, out var listResult))
            return listResult;

        // :split [file] :vsplit [file]（:vertical split も縦）
        // Vim と同じく略し方はどれでも：sp[lit]・new・vs[plit]・vne[w]
        if (TrySplitCommand(cmd, out var splitVertical, out var splitPath))
        {
            return new ExResult(true, null, new SplitRequestedEvent(splitVertical || modifiers.Vertical,
                string.IsNullOrWhiteSpace(splitPath) ? null : splitPath));
        }

        // :grep [!] {pattern} [{glob}]  /  :vimgrep [!] /{pattern}/[flags] [{glob}]
        if (cmd.StartsWith("grep") && (cmd.Length == 4 || cmd[4] is ' ' or '!'))
        {
            var rest = cmd.Length > 4 ? cmd[4..].TrimStart('!').Trim() : "";
            if (string.IsNullOrEmpty(rest)) return new ExResult(false, "E471: Argument required");
            ParseGrepPattern(rest, out var gpat, out var gglob, out var gic);
            return new ExResult(true, null, new GrepRequestedEvent(gpat, gglob, gic));
        }
        if ((cmd.StartsWith("vimgrep") && (cmd.Length == 7 || cmd[7] is ' ' or '!')) ||
            (cmd.StartsWith("vim") && cmd.Length > 3 && cmd[3] is ' ' or '!'))
        {
            var verbLength = cmd.StartsWith("vimgrep", StringComparison.Ordinal) ? 7 : 3;
            var rest = cmd.Length > verbLength ? cmd[verbLength..].TrimStart('!').Trim() : "";
            if (string.IsNullOrEmpty(rest)) return new ExResult(false, "E471: Argument required");
            ParseVimgrepPattern(rest, out var vpat, out var vglob, out var vic);
            return new ExResult(true, null, new GrepRequestedEvent(vpat, vglob, vic));
        }

        // :grepreplace /{pattern}/{replacement}/[flags] [{glob}]
        // :creplace {replacement} replaces the current grep quickfix results in the host UI.
        if (cmd.StartsWith("grepreplace") && (cmd.Length == 11 || cmd[11] is ' ' or '!') ||
            cmd.StartsWith("greplace") && (cmd.Length == 8 || cmd[8] is ' ' or '!'))
        {
            var verbLength = cmd.StartsWith("grepreplace", StringComparison.Ordinal) ? 11 : 8;
            var rest = cmd.Length > verbLength ? cmd[verbLength..].TrimStart('!').Trim() : "";
            if (string.IsNullOrEmpty(rest)) return new ExResult(false, "E471: Argument required");
            if (!TryParseProjectReplace(rest, out var pattern, out var replacement, out var glob, out var ignoreCase, out var parseError))
                return new ExResult(false, parseError);
            return new ExResult(true, null, new ProjectReplaceRequestedEvent(pattern, replacement, glob, ignoreCase));
        }
        if (cmd.StartsWith("creplace") && (cmd.Length == 8 || cmd[8] is ' ' or '!'))
        {
            var rest = cmd.Length > 8 ? cmd[8..].TrimStart('!').Trim() : "";
            return new ExResult(true, null, new QuickfixReplaceRequestedEvent(rest));
        }

        // :s / :& / :&& / :~ / :g / :v / :sort / :retab — see ExCommands/SubstituteCommands.cs
        if (_substituteCommands.TryHandle(cmd, range, cursor, out var substituteResult))
            return substituteResult;

        // :d :y :pu :j :> :< :p :# :nu :l :k :mark :m :t :co := — see ExCommands/LineEditCommands.cs
        if (_lineEditCommands.TryHandle(cmd, range, cursor, out var lineEditResult))
            return lineEditResult;

        // :[range]!{cmd} — 範囲ありは行をコマンドに通して置き換え、範囲なしは実行して出力を見せる。
        // 実行は UI スレッドの外（コントロールがワーカーで走らせ、CompleteShellCommand で戻す）。:!! は前回のコマンド。
        if (cmd.StartsWith('!') && cmd.Length > 1)
        {
            var shellCmd = cmd[1..].Trim();
            if (shellCmd.StartsWith('!')) shellCmd = (_lastShellCommand ?? "") + shellCmd[1..];
            if (string.IsNullOrEmpty(shellCmd)) return new ExResult(false, "E34: No previous command");
            _lastShellCommand = shellCmd;
            var text = _bufferManager.Current.Text;
            if (string.IsNullOrEmpty(range))
                return new ExResult(true, null, new ShellCommandRequestedEvent(new ShellCommandRequest(
                    shellCmd, ShellCommandMode.Show, cursor.Line, cursor.Line, null, text.Version, EffectiveWorkingDirectory, _bufferManager.Current.Id)));
            if (!_rangeResolver.TryResolve(range, cursor, out var filterStart, out var filterEnd, out var filterError, out _))
                return new ExResult(false, filterError);
            var input = string.Join("\n", text.GetLines(filterStart, filterEnd)) + "\n";
            return new ExResult(true, null, new ShellCommandRequestedEvent(new ShellCommandRequest(
                shellCmd, ShellCommandMode.Filter, filterStart, filterEnd, input, text.Version, EffectiveWorkingDirectory, _bufferManager.Current.Id)));
        }

        // :preview  :mdpreview
        if (cmd == "preview" || cmd == "mdpreview")
            return new ExResult(true, null, new MarkdownPreviewRequestedEvent());

        // :terms  :termnext  :termprev  :termselect N  :termclose[!] [N]
        if (cmd == "terms")
            return new ExResult(true, null, new TerminalCommandRequestedEvent(TerminalCommandKind.List));

        if (cmd == "termnext")
            return new ExResult(true, null, new TerminalCommandRequestedEvent(TerminalCommandKind.Next));

        if (cmd == "termprev")
            return new ExResult(true, null, new TerminalCommandRequestedEvent(TerminalCommandKind.Previous));

        if (cmd == "termselect" || cmd.StartsWith("termselect "))
        {
            var rest = cmd.Length > "termselect".Length
                ? cmd["termselect".Length..].Trim()
                : "";
            if (!TryParseTerminalNumber(rest, out var terminalNumber))
                return new ExResult(false, "Invalid terminal number");
            return new ExResult(true, null, new TerminalCommandRequestedEvent(TerminalCommandKind.Select, terminalNumber));
        }

        if (cmd == "termclose" || cmd == "termclose!" || cmd.StartsWith("termclose ") || cmd.StartsWith("termclose! "))
        {
            var force = cmd.StartsWith("termclose!");
            var prefixLength = force ? "termclose!".Length : "termclose".Length;
            var rest = cmd.Length > prefixLength ? cmd[prefixLength..].Trim() : "";
            if (rest.Length == 0)
                return new ExResult(true, null, new TerminalCommandRequestedEvent(TerminalCommandKind.Close, Force: force));
            if (!TryParseTerminalNumber(rest, out var terminalNumber))
                return new ExResult(false, "Invalid terminal number");
            return new ExResult(true, null, new TerminalCommandRequestedEvent(TerminalCommandKind.Close, terminalNumber, force));
        }

        // :terminal [cmd]  :term [cmd]
        if (cmd == "terminal" || cmd == "term" || cmd.StartsWith("terminal ") || cmd.StartsWith("term "))
        {
            var rest = cmd.Contains(' ') ? cmd[(cmd.IndexOf(' ') + 1)..].Trim() : null;
            return new ExResult(true, null, new TerminalRequestedEvent(rest?.Length > 0 ? rest : null));
        }

        // :mksession[!] [file]  :mks[!] [file]
        var mks = Regex.Match(cmd, @"^mks(?:e|es|ess|essi|essio|ession)?(?<bang>!)?(?:\s+(?<file>.*))?$");
        if (mks.Success)
        {
            var path = mks.Groups["file"].Value.Trim();
            if (path.Length == 0) path = "Session.vim";
            if (!Path.IsPathRooted(path)) path = Path.GetFullPath(Path.Combine(EffectiveWorkingDirectory ?? Directory.GetCurrentDirectory(), path));
            if (!mks.Groups["bang"].Success && File.Exists(path))
                return new ExResult(false, $"E189: \"{path}\" exists (add ! to override)");
            return new ExResult(true, null, new MkSessionRequestedEvent(path));
        }

        // :source [file]  :so [file]
        if (cmd.StartsWith("source ") || cmd.StartsWith("so ") || cmd == "source" || cmd == "so")
        {
            var rest = cmd.Contains(' ') ? cmd[(cmd.IndexOf(' ') + 1)..].Trim() : "";
            if (rest.Length == 0) return new ExResult(false, "E471: Argument required");
            if (!Path.IsPathRooted(rest) && !rest.StartsWith('~'))
                rest = Path.GetFullPath(Path.Combine(EffectiveWorkingDirectory ?? Directory.GetCurrentDirectory(), rest));
            return new ExResult(true, null, new SourceRequestedEvent(rest));
        }

        // :scriptnames — list sourced vim scripts in load order
        if (cmd == "scriptnames" || cmd == "script")
            return new ExResult(true, FormatScriptNames());

        // :unlet[!] {var} …
        var unlet = Regex.Match(cmd, @"^unl(?:e|et)?(?<bang>!)?\s+(?<vars>.+)$");
        if (unlet.Success)
        {
            foreach (var name in unlet.Groups["vars"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var key = name.StartsWith("g:", StringComparison.Ordinal) ? name[2..] : name;
                if (!_variables.Remove(key) && !_variables.Remove(name) && !unlet.Groups["bang"].Success)
                    return new ExResult(false, $"E108: No such variable: \"{name}\"");
            }
            return new ExResult(true);
        }

        // :call/:function/:if/:for (interactive stubs; real evaluation happens in ScriptingCommands) — see ExCommands/ScriptingCommands.cs
        if (_scriptingCommands.TryHandle(cmd, cursor, out var scriptingResult))
            return scriptingResult;

        // :changes
        if (cmd == "changes")
            return new ExResult(true, _markManager.FormatChangeList());

        // :undolist — display the current linear undo/redo history
        if (cmd == "undolist" || cmd == "undol")
            return new ExResult(true, _bufferManager.Current.Undo.FormatUndoList());

        // :undo — single undo step (like normal-mode `u`); :undo {N} — jump to change N
        // (searches the current undo stack, the current redo stack, then archived branches).
        if (cmd == "undo" || cmd == "u" || cmd == "un" || cmd.StartsWith("undo ") || cmd.StartsWith("u "))
        {
            var space = cmd.IndexOf(' ');
            var argument = space >= 0 ? cmd[(space + 1)..].Trim() : "";
            return ExecuteUndoCommand(argument, cursor);
        }

        // :red[o] — one redo step (like Ctrl-R)
        if (cmd is "red" or "redo")
        {
            var vbuf = _bufferManager.Current;
            var state = vbuf.Undo.Redo(vbuf.Text, cursor);
            if (state == null) return new ExResult(true, "Already at newest change");
            return new ExResult(true, "1 change redone", RestoredCursor: state.Cursor, BufferRestored: true);
        }

        // :earlier {N}[s|m|h] / :later {N}[s|m|h]
        if (cmd == "earlier" || cmd.StartsWith("earlier ") || cmd == "ea" || cmd.StartsWith("ea ") ||
            cmd == "later"   || cmd.StartsWith("later ") || cmd == "lat" || cmd.StartsWith("lat "))
        {
            var space = cmd.IndexOf(' ');
            var verb = space >= 0 ? cmd[..space] : cmd;
            verb = verb.StartsWith("ea", StringComparison.Ordinal) ? "earlier" : "later";
            var argument = space >= 0 ? cmd[(space + 1)..].Trim() : "1";
            return ExecuteUndoTraversal(verb, argument, cursor);
        }

        // :jumps
        if (cmd == "jumps" || cmd == "ju")
            return new ExResult(true, _markManager.FormatJumpList());

        // :[range]center [width]  :[range]right [width]  :[range]left [indent]
        var align = Regex.Match(cmd, @"^(?<verb>ce|cen|cent|cente|center|ri|rig|righ|right|le|lef|left)(?:\s+(?<w>\d+))?$");
        if (align.Success)
        {
            var verbText = align.Groups["verb"].Value;
            string verb = verbText.StartsWith("ce") ? "center" : verbText.StartsWith("ri") ? "right" : "left";
            int width = align.Groups["w"].Success ? int.Parse(align.Groups["w"].Value) : verb == "left" ? 0 : _options.TextWidth;
            if (!_rangeResolver.TryResolve(range, cursor, out _, out _, out var alignError, out _))
                return new ExResult(false, alignError);
            return ExecuteAlign(verb, width, range, cursor);
        }

        // :digraphs — list all available digraphs
        if (cmd is "digraphs" or "digraph" or "dig")
            return new ExResult(true, DiGraphs.DisplayText);

        // :abbreviate / :ab / :iabbrev / :iab — list or add abbreviations
        if (cmd is "abbreviate" or "ab" or "iabbrev" or "iab")
        {
            if (_abbreviations.Count == 0) return new ExResult(true, "No abbreviations defined");
            var list = string.Join(", ", _abbreviations.Select(kv => $"{kv.Key} => {kv.Value}"));
            return new ExResult(true, list);
        }
        if (cmd.StartsWith("abbreviate ") || cmd.StartsWith("ab ") ||
            cmd.StartsWith("iabbrev ") || cmd.StartsWith("iab "))
        {
            var rest = cmd[(cmd.IndexOf(' ') + 1)..].Trim();
            var parts = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2) return new ExResult(false, "Usage: :iab <lhs> <rhs>");
            _abbreviations[parts[0]] = parts[1];
            return new ExResult(true);
        }

        // :unabbreviate / :una / :iunabbrev / :iuna — remove abbreviation
        if (cmd.StartsWith("unabbreviate ") || cmd.StartsWith("una ") ||
            cmd.StartsWith("iunabbrev ") || cmd.StartsWith("iuna "))
        {
            var lhs = cmd[(cmd.IndexOf(' ') + 1)..].Trim();
            if (!_abbreviations.Remove(lhs))
                return new ExResult(false, $"No such abbreviation: {lhs}");
            return new ExResult(true);
        }

        // :history [type]  :his [type]
        if (cmd == "history" || cmd == "his" ||
            cmd.StartsWith("history ") || cmd.StartsWith("his "))
        {
            var arg = cmd.Contains(' ') ? cmd[(cmd.IndexOf(' ') + 1)..].Trim() : "";
            return ExecuteHistory(arg);
        }

        // :bufdo / :windo / :tabdo {cmd} — ホストがバッファを持つならホストに順に回してもらう
        var doMatch = Regex.Match(cmd, @"^(?<verb>bufdo|bufd|windo|tabdo|tabd)(?<bang>!)?(?:\s+(?<sub>.*))?$");
        if (doMatch.Success)
        {
            var subCmd = doMatch.Groups["sub"].Value.Trim();
            if (string.IsNullOrEmpty(subCmd))
                return new ExResult(false, "E471: Argument required");
            if (Workbench is { } wb)
            {
                var err = wb.RunInBuffers(null, subCmd);
                return err == null ? new ExResult(true) : new ExResult(false, err);
            }
            return ExecuteBufdo(subCmd);
        }

        // :noh / :nohlsearch — temporarily clear search highlight without disabling hlsearch.
        // HlSearch stays true so that n/N will re-enable highlights on the next search move.
        if (cmd is "noh" or "nohl" or "nohlsearch" or "nohls")
            return new ExResult(true, null, new SearchResultChangedEvent("", 0));

        // :pwd — このエディタの作業フォルダー（相対パスの基点）。プロセスの作業フォルダーは変えない・見ない。
        if (cmd is "pwd" or "pw")
            return new ExResult(true, EffectiveWorkingDirectory ?? Directory.GetCurrentDirectory());

        // :cd [dir] / :lcd [dir] / :tcd [dir] / :chdir [dir] — 作業フォルダーを変える（:cd - で前へ戻る）
        var cd = Regex.Match(cmd, @"^(?:cd|lcd|lch|lchdir|tcd|tch|tchdir|chd|chdir)(?<bang>!)?(?:\s+(?<dir>.*))?$");
        if (cd.Success)
        {
            string cdArg = cd.Groups["dir"].Value.Trim();
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string targetDir;
            if (string.IsNullOrEmpty(cdArg) || cdArg == "~")
                targetDir = home;
            else if (cdArg == "-")
            {
                if (_previousWorkingDirectory == null) return new ExResult(false, "E186: No previous directory");
                targetDir = _previousWorkingDirectory;
            }
            else if (cdArg.StartsWith("~/") || cdArg.StartsWith("~\\"))
                targetDir = home + cdArg[1..];
            else if (Path.IsPathRooted(cdArg))
                targetDir = cdArg;
            else
                targetDir = Path.Combine(EffectiveWorkingDirectory ?? Directory.GetCurrentDirectory(), cdArg);

            try
            {
                var full = Path.GetFullPath(targetDir);
                if (!Directory.Exists(full)) return new ExResult(false, $"E344: Can't find directory \"{cdArg}\" in cdpath");
                _previousWorkingDirectory = EffectiveWorkingDirectory;
                WorkingDirectory = full;
                return new ExResult(true, full);
            }
            catch (Exception ex)
            {
                return new ExResult(false, ex.Message);
            }
        }

        // :registers/:marks/:delmarks — see ExCommands/RegisterMarkCommands.cs
        if (_registerMarkCommands.TryHandle(cmd, range, cursor, out var registerMarkResult))
            return registerMarkResult;

        // :h[elp] [topic]
        var help = Regex.Match(cmd, @"^h(?:e|el|elp)?(?:\s+(?<topic>.*))?$");
        if (help.Success)
        {
            var topic = help.Groups["topic"].Value;
            var text = ExCommands.HelpText.Format(topic);
            return text.Length == 0 ? new ExResult(false, $"E149: Sorry, no help for {topic}") : new ExResult(true, text);
        }

        // :mes[sages] [clear]
        var messages = Regex.Match(cmd, @"^mes(?:s|sa|sag|sage|sages)?(?:\s+(?<arg>\S+))?$");
        if (messages.Success)
        {
            if (messages.Groups["arg"].Value == "clear") { _messages.Clear(); return new ExResult(true); }
            return new ExResult(true, _messages.Count == 0 ? "" : string.Join("\n", _messages));
        }

        // :redr[aw][!] — 描画は常に最新なので何もしない
        if (Regex.IsMatch(cmd, @"^redr(?:a|aw)?!?$"))
            return new ExResult(true);

        // ユーザー定義コマンド（:command で定義した、大文字で始まる名前）
        if (cmd.Length > 0 && char.IsUpper(cmd[0]))
        {
            int line1 = cursor.Line + 1, line2 = cursor.Line + 1;
            bool hasRange = range.Length > 0;
            if (hasRange)
            {
                if (!_rangeResolver.TryResolve(range, cursor, out var s, out var e, out var rangeErr, out _))
                    return new ExResult(false, rangeErr);
                line1 = s + 1;
                line2 = e + 1;
            }
            if (UserCommands.TryExpand(cmd, range, line1, line2, hasRange, out var expanded, out var userError))
            {
                if (userError != null) return new ExResult(false, userError);
                if (++_userCommandDepth > 20) { _userCommandDepth--; return new ExResult(false, "E169: Command too recursive"); }
                try { return (NestedExecute ?? ExecuteNoHistory)(expanded!, cursor); }
                finally { _userCommandDepth--; }
            }
        }

        if (_commandRegistry.TryExecuteSynchronously(cmd, rawCommand, range, cursor, _services, out var extensionResult))
            return extensionResult;
        return new ExResult(false, $"E492: Not an editor command: {cmd}");
    }

    private static bool IsCommandDefinition(string cmd) =>
        Regex.IsMatch(cmd, @"^(com|comm|comma|comman|command)(!|\s|$)") ||
        Regex.IsMatch(cmd, @"^delc(o|om|omm|omma|omman|ommand)?\s") || cmd is "comc" or "comclear";

    // :setf {type} / :set ft={type} / :setlocal filetype={type} / :filetype [on|off|plugin …]
    private bool TryHandleFileType(string cmd, out ExResult result)
    {
        result = default!;
        var setf = Regex.Match(cmd, @"^setf(?:i|il|ile|ilet|ilety|iletyp|iletype)?\s+(?<type>\S+)$");
        if (setf.Success)
        {
            result = new ExResult(true, null, new FileTypeRequestedEvent(setf.Groups["type"].Value));
            return true;
        }
        var setft = Regex.Match(cmd, @"^(?:set|se|setl|setlocal)\s+(?:ft|filetype)=(?<type>\S*)$");
        if (setft.Success)
        {
            result = new ExResult(true, null, new FileTypeRequestedEvent(setft.Groups["type"].Value));
            return true;
        }
        if (Regex.IsMatch(cmd, @"^(?:set|se|setl|setlocal)\s+(?:ft|filetype)\??$"))
        {
            result = new ExResult(true, $"  filetype={FileTypeProvider?.Invoke() ?? ""}");
            return true;
        }
        var ft = Regex.Match(cmd, @"^filet(?:y|yp|ype)?(?:\s+(?<args>.*))?$");
        if (ft.Success)
        {
            var args = ft.Groups["args"].Value.Trim();
            result = args.Length == 0
                ? new ExResult(true, "filetype detection:ON  plugin:ON  indent:ON")
                : Regex.IsMatch(args, @"^(?:(?:plugin|indent)\s+)*(?:on|off)$|^detect$")
                    ? new ExResult(true)
                    : new ExResult(false, $"E475: Invalid argument: {args}");
            return true;
        }
        return false;
    }

    private static (string Command, string Range) ParseExtensionCommand(string rawCommand)
    {
        var command = rawCommand.Trim();
        if (command.Length == 0) return ("", "");
        TryScanRangePrefix(command, out var range, out var commandStart);
        return (command[commandStart..].Trim(), range);
    }

    private ExResult ExecuteUndoCommand(string argument, CursorPosition cursor)
    {
        var vbuf = _bufferManager.Current;

        if (string.IsNullOrWhiteSpace(argument))
        {
            var state = vbuf.Undo.Undo(vbuf.Text, cursor);
            if (state == null) return new ExResult(true, "Already at oldest change");
            return new ExResult(true, "1 change undone", RestoredCursor: state.Cursor, BufferRestored: true);
        }

        if (!int.TryParse(argument, out var changeNumber) || changeNumber < 0)
            return new ExResult(false, "Invalid argument");

        var result = vbuf.Undo.JumpToChangeNumber(changeNumber, vbuf.Text, cursor);
        if (result == null)
            return new ExResult(false, $"E830: Undo number {changeNumber} not found");

        if (result.Count == 0)
            return new ExResult(true, "Already at oldest change");

        return new ExResult(
            true,
            $"Change {changeNumber}",
            RestoredCursor: result.State?.Cursor,
            BufferRestored: true);
    }

    private ExResult ExecuteUndoTraversal(string verb, string argument, CursorPosition cursor)
    {
        if (!TryParseUndoTraversalArgument(argument, out var amount, out var unit))
            return new ExResult(false, string.IsNullOrWhiteSpace(argument) ? "Argument required" : "Invalid argument");

        var vbuf = _bufferManager.Current;
        UndoTraversalResult result;
        if (unit == '\0')
        {
            result = verb == "earlier"
                ? vbuf.Undo.Earlier(vbuf.Text, cursor, amount)
                : vbuf.Undo.Later(vbuf.Text, cursor, amount);
        }
        else
        {
            var span = unit switch
            {
                's' => TimeSpan.FromSeconds(amount),
                'm' => TimeSpan.FromMinutes(amount),
                'h' => TimeSpan.FromHours(amount),
                _ => TimeSpan.Zero
            };
            result = verb == "earlier"
                ? vbuf.Undo.Earlier(vbuf.Text, cursor, span)
                : vbuf.Undo.Later(vbuf.Text, cursor, span);
        }

        if (result.Count == 0)
        {
            var edge = verb == "earlier" ? "oldest" : "newest";
            return new ExResult(true, $"Already at {edge} change");
        }

        var action = verb == "earlier" ? "undone" : "redone";
        var noun = result.Count == 1 ? "change" : "changes";
        return new ExResult(
            true,
            $"{result.Count} {noun} {action}",
            RestoredCursor: result.State?.Cursor,
            BufferRestored: true);
    }

    private static bool TryParseUndoTraversalArgument(string argument, out int amount, out char unit)
    {
        amount = 0;
        unit = '\0';

        var match = Regex.Match(argument.Trim(), @"^(\d+)([smh]?)$");
        if (!match.Success) return false;
        if (!int.TryParse(match.Groups[1].Value, out amount) || amount <= 0) return false;

        var unitText = match.Groups[2].Value;
        unit = unitText.Length == 0 ? '\0' : unitText[0];
        return true;
    }

    // Range-prefix scanning, range→line resolution, and regex construction — see ExCommands/RangeResolver.cs
    private static Regex? TryBuildRegex(string pattern, bool ignoreCase, out string? error) =>
        ExCommands.RangeResolver.TryBuildRegex(pattern, ignoreCase, out error);

    private static bool TryScanRangePrefix(string cmd, out string range, out int cmdStart) =>
        ExCommands.RangeResolver.TryScanRangePrefix(cmd, out range, out cmdStart);

    internal bool TryResolveRange(string range, CursorPosition cursor, out int startLine, out int endLine, out string? error) =>
        _rangeResolver.TryResolve(range, cursor, out startLine, out endLine, out error, out _);

    internal void ResolveRange(string range, CursorPosition cursor, int lineCount, ref int startLine, ref int endLine) =>
        _rangeResolver.ResolveRange(range, cursor, lineCount, ref startLine, ref endLine);

    private (TextBuffer buf, int startLine, int endLine) ResolveRangeClamped(string range, CursorPosition cursor)
    {
        var buf = _bufferManager.Current.Text;
        int startLine = cursor.Line, endLine = cursor.Line;
        ResolveRange(range, cursor, buf.LineCount, ref startLine, ref endLine);
        startLine = Math.Clamp(startLine, 0, buf.LineCount - 1);
        endLine = Math.Clamp(endLine, startLine, buf.LineCount - 1);
        return (buf, startLine, endLine);
    }

    private ExResult ExecuteAlign(string verb, int width, string range, CursorPosition cursor)
    {
        var (buf, startLine, endLine) = ResolveRangeClamped(range, cursor);
        for (int l = startLine; l <= endLine; l++)
        {
            var line = buf.GetLine(l);
            var trimmed = line.Trim();
            string aligned = verb switch
            {
                "left"   => new string(' ', Math.Max(0, width)) + trimmed,   // :left [indent]
                "right"  => trimmed.PadLeft(width),
                _        => CenterText(trimmed, width),
            };
            if (aligned != line)
                buf.ReplaceLine(l, aligned);
        }
        return new ExResult(true, $"{endLine - startLine + 1} line(s) aligned", TextModified: true);
    }

    private static string CenterText(string text, int width)
    {
        if (text.Length >= width) return text;
        int totalPad = width - text.Length;
        return text.PadLeft(text.Length + totalPad / 2);
    }


    private static readonly string[] NewlineSeparators = ["\r\n", "\n"];

    private static bool TryParseQuickfixNav(string cmd, string shortName, string longName, out int count)
    {
        count = 1;
        // :cn or :cnext
        if (cmd == shortName || cmd == longName) return true;
        // :3cn or :3cnext (count prefix)
        foreach (var name in new[] { shortName, longName })
        {
            if (cmd.EndsWith(name, StringComparison.Ordinal))
            {
                var prefix = cmd[..^name.Length];
                if (int.TryParse(prefix, out var n) && n > 0) { count = n; return true; }
            }
        }
        return false;
    }

    private static int ApplyRangeCount(string range, int count) =>
        int.TryParse(range, out var rangeCount) && rangeCount > 0 ? rangeCount : count;

    // :cc [N] / :[N]cc — N 番目（0 始まりで返す）。N なしは今の項目（-1）。
    private static bool TryParseQuickfixGoto(string cmd, string range, out int index) =>
        TryParseListGoto(cmd, range, "cc", out index);

    // :ll [N] / :[N]ll
    private static bool TryParseLocationListGoto(string cmd, string range, out int index) =>
        TryParseListGoto(cmd, range, "ll", out index);

    private static bool TryParseListGoto(string cmd, string range, string verb, out int index)
    {
        index = -1;
        var m = Regex.Match(cmd, "^" + verb + @"!?(?:\s+(?<n>\d+))?$");
        if (!m.Success) return false;
        if (m.Groups["n"].Success && int.TryParse(m.Groups["n"].Value, out var n) && n >= 1) index = n - 1;
        else if (int.TryParse(range, out var r) && r >= 1) index = r - 1;
        return true;
    }

    // Parse ":grep pattern [glob]" or ":grep /pattern/[flags] [glob]"
    private static void ParseGrepPattern(string rest, out string pattern, out string? fileGlob, out bool ignoreCase)
    {
        ignoreCase = false;
        fileGlob = null;

        if (rest.StartsWith('/'))
        {
            var closeSlash = rest.IndexOf('/', 1);
            if (closeSlash > 0)
            {
                pattern = rest[1..closeSlash];
                ParseFlagsAndGlob(rest[(closeSlash + 1)..], out var flags, out var globPart);
                ignoreCase = flags.Contains('i');
                fileGlob = string.IsNullOrEmpty(globPart) ? null : globPart;
                return;
            }
        }

        // "pattern [glob]" — last whitespace token is glob if it looks like one
        var lastSpace = rest.LastIndexOf(' ');
        if (lastSpace >= 0)
        {
            var lastToken = rest[(lastSpace + 1)..];
            if (lastToken.Contains('*') || lastToken == "%")
            {
                pattern = rest[..lastSpace].Trim();
                fileGlob = lastToken;
                return;
            }
        }

        pattern = rest;
    }

    // Parse ":vimgrep /pattern/[flags] [glob]"
    private static void ParseVimgrepPattern(string rest, out string pattern, out string? fileGlob, out bool ignoreCase)
    {
        ignoreCase = false;
        fileGlob = null;

        if (rest.StartsWith('/'))
        {
            var closeSlash = rest.IndexOf('/', 1);
            if (closeSlash > 0)
            {
                pattern = rest[1..closeSlash];
                ParseFlagsAndGlob(rest[(closeSlash + 1)..], out var flags, out var globPart);
                ignoreCase = flags.Contains('i');
                fileGlob = string.IsNullOrEmpty(globPart) ? null : globPart;
                return;
            }
        }

        // Fallback: no delimiter → treat whole thing as pattern
        pattern = rest;
    }

    private static bool TryParseProjectReplace(
        string rest,
        out string pattern,
        out string replacement,
        out string? fileGlob,
        out bool ignoreCase,
        out string? error)
    {
        pattern = "";
        replacement = "";
        fileGlob = null;
        ignoreCase = false;
        error = null;

        if (string.IsNullOrEmpty(rest))
        {
            error = "E471: Argument required";
            return false;
        }

        var delimiter = rest[0];
        if (char.IsWhiteSpace(delimiter))
        {
            error = "E476: Invalid command";
            return false;
        }

        var patternEnd = FindUnescaped(rest, delimiter, 1);
        if (patternEnd < 0)
        {
            error = "E476: Invalid command";
            return false;
        }

        var replacementEnd = FindUnescaped(rest, delimiter, patternEnd + 1);
        if (replacementEnd < 0)
        {
            error = "E476: Invalid command";
            return false;
        }

        pattern = UnescapeDelimiter(rest[1..patternEnd], delimiter);
        replacement = UnescapeDelimiter(rest[(patternEnd + 1)..replacementEnd], delimiter);

        var after = rest[(replacementEnd + 1)..];
        if (after.Trim().Length == 0)
            return true;

        ParseFlagsAndGlob(after, out var flags, out var globPart);
        ignoreCase = flags.Contains('i');
        fileGlob = string.IsNullOrEmpty(globPart) ? null : globPart;
        return true;
    }

    private static void ParseFlagsAndGlob(string text, out string flags, out string glob)
    {
        flags = "";
        glob = "";

        if (string.IsNullOrEmpty(text))
            return;

        if (char.IsWhiteSpace(text[0]))
        {
            glob = text.Trim();
            return;
        }

        var splitIndex = text.IndexOfAny([' ', '\t']);
        if (splitIndex < 0)
        {
            flags = text;
            return;
        }

        flags = text[..splitIndex];
        glob = text[(splitIndex + 1)..].Trim();
    }

    private static int FindUnescaped(string text, char value, int startIndex)
    {
        var escaped = false;
        for (var i = startIndex; i < text.Length; i++)
        {
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (text[i] == '\\')
            {
                escaped = true;
                continue;
            }

            if (text[i] == value)
                return i;
        }

        return -1;
    }

    private static string UnescapeDelimiter(string text, char delimiter)
    {
        return text.Replace("\\" + delimiter, delimiter.ToString(), StringComparison.Ordinal);
    }

    private ExResult ExecuteHistory(string type)
    {
        bool showCmd    = type is "" or ":" or "cmd" or "command" or "all";
        bool showSearch = type is "" or "all" or "/" or "?" or "search";

        if (type.Length > 0 && !showCmd && !showSearch)
            return new ExResult(false, $"E488: Trailing characters: {type}");

        var sb = new System.Text.StringBuilder();

        if (showCmd && _history.Count > 0)
        {
            sb.AppendLine("  #  cmd history");
            for (int i = 0; i < _history.Count; i++)
                sb.AppendLine($"{_history.Count - i,4}  {_history[i]}");
        }

        if (showSearch && _searchHistory.Count > 0)
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.AppendLine("  #  search history");
            for (int i = 0; i < _searchHistory.Count; i++)
                sb.AppendLine($"{_searchHistory.Count - i,4}  {_searchHistory[i]}");
        }

        if (sb.Length == 0)
            return new ExResult(true, "No history");

        return new ExResult(true, sb.ToString().TrimEnd());
    }

    // Extract the optional argument after a command verb — see ExCommands/RangeResolver.cs
    private static string GetCommandArg(string cmd) => ExCommands.RangeResolver.GetCommandArg(cmd);

    private ExResult ExecuteBufdo(string subCmd)
    {
        var buffers = _bufferManager.Buffers;
        if (buffers.Count == 0) return new ExResult(true);

        var errors = new List<string>();
        var zero = new CursorPosition(0, 0);
        for (int i = 0; i < buffers.Count; i++)
        {
            _bufferManager.GoTo(i);
            // Execute sub-command without recording it in history (it's an internal iteration).
            // Commands like :%s/…/…/g work correctly because they carry their own range.
            var result = (NestedExecute ?? ExecuteNoHistory)(subCmd, zero);
            if (!result.Success && result.Message != null)
                errors.Add($"[{buffers[i].Name}] {result.Message}");
        }

        if (errors.Count > 0)
            return new ExResult(false, string.Join("; ", errors));
        return new ExResult(true, null, null, true);
    }

    /// <summary>Executes without recording in the command history (the engine records the typed line itself).</summary>
    public ExResult ExecuteWithoutHistory(string cmdLine, CursorPosition cursor) => ExecuteNoHistory(cmdLine, cursor);

    // Execute a command without recording it in the command history (used for internal iteration).
    private ExResult ExecuteNoHistory(string cmdLine, CursorPosition cursor)
    {
        _suppressHistory++;
        try { return Execute(cmdLine, cursor); }
        finally { _suppressHistory--; }
    }


    // ─────────────── MAP LISTING ───────────────

    private static string BuildMapListing(string modePrefix, Dictionary<string, string> maps)
    {
        if (maps.Count == 0) return "(no mappings)";
        return string.Join('\n', maps.Select(kvp => $"{modePrefix}  {kvp.Key}  {kvp.Value}"));
    }

    // ─────────────── TAB COMPLETION ───────────────

    private static readonly string[] AllCommandNames =
    [
        "q", "quit", "q!", "quit!",
        "wq", "wq!", "x", "x!", "xit", "exit",
        "qa", "qa!", "qall", "qall!",
        "w", "write",
        "e", "e!", "edit", "edit!",
        "set",
        "colorscheme", "colo",
        "syntax",
        "bn", "bnext", "bp", "bprev",
        "b", "bd", "bdelete",
        "tabnew", "tabedit", "tabe",
        "tabn", "tabnext", "tabp", "tabprev", "tabprevious",
        "tabc", "tabc!", "tabclose", "tabclose!",
        "split", "sp", "new",
        "vsplit", "vs", "vnew",
        "Format", "Rename", "QuickFix", "CodeAction", "CodeActions", "FixAll", "Symbols", "sym", "outline", "digraphs",
        "Lsp", "LspList", "LspAdd", "LspRemove", "LspReset",
        "Fmt", "FmtList", "FmtSet", "FmtRemove",
        "read", "r",
        "JumpWord", "JumpSelect", "JumpLine",
        "Git blame", "Gblame",
        "Git status", "Gstatus", "gs",
        "Git commit", "Gcommit",
        "Git stage", "Gstage",
        "Git unstage", "Gunstage",
        "Git diff", "Gdiff",
        "Git log", "Glog",
        "Git push", "Gpush",
        "Git pull", "Gpull",
        "copen", "cope", "clist", "cl",
        "cclose", "ccl",
        "cn", "cnext", "cp", "cprev",
        "diagnostics", "diag",
        "lopen", "lope", "llist", "lli",
        "lclose", "lcl",
        "ln", "lnext", "lp", "lprev", "lprevious", "ll",
        "sort",
        "move", "m", "copy", "co", "t",
        "center", "right", "left",
        "normal", "norm", "normal!", "norm!",
        "g", "global", "v", "vglobal",
        "grep", "vimgrep", "grepreplace", "greplace", "creplace",
        "nmap", "nnoremap", "imap", "inoremap", "vmap", "vnoremap",
        "map",
        "unmap", "nunmap", "iunmap", "vunmap",
        "let", "for", "endfor", "function", "endfunction", "call",
        "history", "his",
        "preview", "mdpreview",
        "terminal", "term",
        "terms", "termnext", "termprev", "termselect", "termclose", "termclose!",
        "mksession", "source",
        "scriptnames", "script",
        "undolist", "undo", "earlier", "later",
        "retab",
    ];

    private static readonly HashSet<string> FileCommands = new(StringComparer.Ordinal)
        { "e", "e!", "edit", "edit!", "w", "write", "split", "sp", "spl", "vsplit", "vs", "vsp", "new", "vnew", "vne",
          "tabnew", "tabedit", "tabe" };

    // 分割のコマンド名（最短の略し方・正式名・縦か）
    private static readonly (string Min, string Full, bool Vertical)[] SplitCommands =
        [("sp", "split", false), ("new", "new", false), ("vs", "vsplit", true), ("vne", "vnew", true)];

    /// <summary>:sp・:spl・:split・:vs・:vsp・:vne … [file] を読む（Vim の略し方どおり）。</summary>
    private static bool TrySplitCommand(string cmd, out bool vertical, out string? path)
    {
        vertical = false;
        path = null;
        int space = cmd.IndexOf(' ');
        var name = space < 0 ? cmd : cmd[..space];
        foreach (var (min, full, isVertical) in SplitCommands)
        {
            if (name.Length < min.Length || !full.StartsWith(name, StringComparison.Ordinal)) continue;
            vertical = isVertical;
            path = space < 0 ? null : cmd[(space + 1)..].Trim();
            return true;
        }
        return false;
    }

    private static readonly string[] KnownColorschemes = ["dracula", "nord", "tokyonight", "onedark", "dark", "light"];

    private static readonly string[] SetOptionNames =
    [
        "number", "nu", "nonumber", "nonu",
        "relativenumber", "rnu", "norelativenumber", "nornu",
        "cursorline", "cul", "nocursorline", "nocul",
        "wrap", "nowrap",
        "expandtab", "et", "noexpandtab", "noet",
        "autoindent", "ai", "noautoindent", "noai",
        "smartindent", "si", "nosmartindent", "nosi",
        "ignorecase", "ic", "noignorecase", "noic",
        "smartcase", "scs", "nosmartcase", "noscs",
        "hlsearch", "hls", "nohlsearch", "nohls",
        "incsearch", "is", "noincsearch", "nois",
        "inccommand", "icm", "noinccommand", "noicm",
        "wrapscan", "ws", "nowrapscan", "nows",
        "hidden", "nohidden",
        "ruler", "noruler",
        "showmode", "noshowmode",
        "showcmd", "noshowcmd",
        "syntax", "nosyntax",
        "tabstop=", "ts=",
        "shiftwidth=", "sw=",
        "scrolloff=", "so=",
        "history=",
        "fontsize=",
        "clipboard=", "cb=",
        "colorscheme=",
        "fileformat=", "ff=",
    ];

    /// <summary>
    /// Returns completion candidates for the given partial command-line text (without the leading ':').
    /// Each returned string is a full replacement for the command line.
    /// </summary>
    public string[] GetCompletions(string partial, string? workingDir = null)
    {
        if (string.IsNullOrEmpty(partial)) return [];

        var spaceIdx = partial.IndexOf(' ');

        // No space yet — complete command names
        if (spaceIdx < 0)
        {
            return AllCommandNames
                .Where(c => c.StartsWith(partial, StringComparison.OrdinalIgnoreCase))
                .OrderBy(c => c)
                .ToArray();
        }

        var cmd = partial[..spaceIdx];
        var arg = partial[(spaceIdx + 1)..];

        // Buffer name completion
        if (cmd is "b" or "buffer" or "bd" or "bdelete")
        {
            return _bufferManager.Buffers
                .Select(b => Path.GetFileName(b.FilePath) ?? "")
                .Where(n => n.Length > 0 && n.StartsWith(arg, StringComparison.OrdinalIgnoreCase))
                .OrderBy(n => n)
                .Select(n => $"{cmd} {n}")
                .ToArray();
        }

        // Colorscheme completion
        if (cmd is "colorscheme" or "colo")
        {
            return KnownColorschemes
                .Where(c => c.StartsWith(arg, StringComparison.OrdinalIgnoreCase))
                .Select(c => $"{cmd} {c}")
                .ToArray();
        }

        // Set option completion
        if (cmd == "set")
        {
            return SetOptionNames
                .Where(o => o.StartsWith(arg, StringComparison.OrdinalIgnoreCase))
                .OrderBy(o => o)
                .Select(o => $"set {o}")
                .ToArray();
        }

        // File path completion
        if (FileCommands.Contains(cmd))
            return CompleteFilePath(cmd, arg, workingDir);

        return [];
    }

    private static string[] CompleteFilePath(string cmdPrefix, string argPartial, string? workingDir)
    {
        try
        {
            var cwd = workingDir ?? Directory.GetCurrentDirectory();
            string baseDir = cwd;
            string prefix;

            if (Path.IsPathRooted(argPartial))
            {
                var dirPart = Path.GetDirectoryName(argPartial) ?? "";
                baseDir = string.IsNullOrEmpty(dirPart) ? (Path.GetPathRoot(argPartial) ?? cwd) : dirPart;
                prefix = Path.GetFileName(argPartial);
            }
            else
            {
                var slashIdx = argPartial.LastIndexOfAny(['/', '\\']);
                if (slashIdx >= 0)
                {
                    baseDir = Path.GetFullPath(Path.Combine(cwd, argPartial[..slashIdx]));
                    prefix = argPartial[(slashIdx + 1)..];
                }
                else
                {
                    prefix = argPartial;
                }
            }

            if (!Directory.Exists(baseDir)) return [];

            var results = new List<string>();

            // Directories first, filtering before sorting
            foreach (var dir in Directory.EnumerateDirectories(baseDir)
                .Where(d => Path.GetFileName(d).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(d => d))
            {
                results.Add($"{cmdPrefix} {MakeRelative(cwd, dir).Replace('\\', '/')}/");
            }

            // Then files, filtering before sorting
            foreach (var file in Directory.EnumerateFiles(baseDir)
                .Where(f => Path.GetFileName(f).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f))
            {
                results.Add($"{cmdPrefix} {MakeRelative(cwd, file).Replace('\\', '/')}");
            }

            return [.. results];
        }
        catch
        {
            return [];
        }
    }

    private string FormatScriptNames()
    {
        if (_scriptNames.Count == 0)
            return "(no scripts sourced)";

        return string.Join('\n', _scriptNames.Select((path, index) => $"{index + 1,3}: {path}"));
    }

    private static string MakeRelative(string basePath, string fullPath)
    {
        try { return Path.GetRelativePath(basePath, fullPath); }
        catch { return fullPath; }
    }

}
