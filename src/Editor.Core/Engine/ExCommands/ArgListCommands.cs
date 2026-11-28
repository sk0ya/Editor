using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Editor.Core.Buffer;
using Editor.Core.Extensibility;
using Editor.Core.Models;

namespace Editor.Core.Engine.ExCommands;

/// <summary>
/// 引数リスト（開くファイルの並び）：:args :next :prev :first :last :argument :argadd :argdelete :wnext :argdo。
/// ファイルを開くのは <see cref="VimEvent.OpenFileRequested"/> でホストへ頼む。
/// </summary>
public class ArgListCommands(BufferManager bufferManager, Func<IEditorWorkbench?> workbench, Func<string?> workingDirectory)
{
    private readonly List<string> _args = [];
    private int _index = -1;

    public IReadOnlyList<string> Arguments => _args;
    public int CurrentIndex => _index;

    private static readonly Regex Verb = new(
        @"^(?<verb>args|ar|argadd|arga|argdelete|argd|argument|argu|next|n|wnext|wn|Next|N|wNext|wN|previous|prev|wprevious|wp|first|fir|rewind|rew|last|la)(?<bang>!)?(?=$|\s|\d)",
        RegexOptions.Compiled);

    public bool TryHandle(string cmd, string range, Func<string, ExResult> executeHere, out ExResult result)
    {
        result = default!;
        if (cmd.StartsWith("argdo ", StringComparison.Ordinal) || cmd.StartsWith("argdo! ", StringComparison.Ordinal))
        {
            result = ArgDo(cmd[(cmd.IndexOf(' ') + 1)..].Trim(), executeHere);
            return true;
        }

        var m = Verb.Match(cmd);
        if (!m.Success) return false;
        var verb = m.Groups["verb"].Value;
        var arg = cmd[m.Length..].Trim();
        int count = int.TryParse(arg, out var c) && c > 0 ? c : int.TryParse(range, out var r) && r > 0 ? r : 1;
        var events = new List<VimEvent>();

        switch (verb)
        {
            case "args" or "ar":
                if (arg.Length == 0) { result = new ExResult(true, Format()); return true; }
                _args.Clear();
                _args.AddRange(Expand(arg));
                if (_args.Count == 0) { result = new ExResult(false, $"E480: No match: {arg}"); return true; }
                _index = 0;
                result = Open(events);
                return true;
            case "argadd" or "arga":
                var add = arg.Length == 0 && bufferManager.Current.FilePath is { } cur ? [cur] : Expand(arg);
                int at = Math.Clamp(_index + 1, 0, _args.Count);
                _args.InsertRange(at, add);
                if (_index < 0) _index = 0;
                result = new ExResult(true, Format());
                return true;
            case "argdelete" or "argd":
            {
                if (arg.Length == 0) { result = new ExResult(false, "E471: Argument required"); return true; }
                var regex = new Regex("^" + Regex.Escape(arg).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase);
                int removed = _args.RemoveAll(a => regex.IsMatch(a) || regex.IsMatch(Path.GetFileName(a)));
                if (removed == 0) { result = new ExResult(false, $"E480: No match: {arg}"); return true; }
                _index = Math.Min(_index, _args.Count - 1);
                result = new ExResult(true, Format());
                return true;
            }
            case "argument" or "argu":
                if (!Require(out result)) return true;
                if (count < 1 || count > _args.Count) { result = new ExResult(false, "E16: Invalid range"); return true; }
                _index = count - 1;
                result = Open(events);
                return true;
            case "next" or "n" or "wnext" or "wn":
                if (!Require(out result)) return true;
                if (arg.Length > 0 && !int.TryParse(arg, out _))
                {
                    // :next file… は :args file… と同じ
                    _args.Clear();
                    _args.AddRange(Expand(arg));
                    _index = 0;
                    result = Open(events);
                    return true;
                }
                if (_index + count >= _args.Count) { result = new ExResult(false, "E165: Cannot go beyond last file"); return true; }
                if (verb.StartsWith('w')) events.Add(VimEvent.SaveRequested(bufferManager.Current.FilePath));
                _index += count;
                result = Open(events);
                return true;
            case "Next" or "N" or "previous" or "prev" or "wNext" or "wN" or "wprevious" or "wp":
                if (!Require(out result)) return true;
                if (_index - count < 0) { result = new ExResult(false, "E164: Cannot go before first file"); return true; }
                if (verb.StartsWith('w')) events.Add(VimEvent.SaveRequested(bufferManager.Current.FilePath));
                _index -= count;
                result = Open(events);
                return true;
            case "first" or "fir" or "rewind" or "rew":
                if (!Require(out result)) return true;
                _index = 0;
                result = Open(events);
                return true;
            case "last" or "la":
                if (!Require(out result)) return true;
                _index = _args.Count - 1;
                result = Open(events);
                return true;
        }
        return false;
    }

    private bool Require(out ExResult result)
    {
        if (_args.Count > 0) { result = default!; return true; }
        result = new ExResult(false, "E163: There is only one file to edit");
        return false;
    }

    private ExResult Open(List<VimEvent> events)
    {
        events.Add(VimEvent.OpenFileRequested(_args[_index]));
        return new ExResult(true, $"\"{_args[_index]}\" ({_index + 1} of {_args.Count})") { Events = events };
    }

    private string Format()
    {
        if (_args.Count == 0) return "";
        var sb = new StringBuilder();
        for (int i = 0; i < _args.Count; i++)
        {
            if (i > 0) sb.Append(' ');
            var name = Path.GetFileName(_args[i]);
            sb.Append(i == _index ? $"[{name}]" : name);
        }
        return sb.ToString();
    }

    private ExResult ArgDo(string command, Func<string, ExResult> executeHere)
    {
        if (command.Length == 0) return new ExResult(false, "E471: Argument required");
        if (_args.Count == 0) return new ExResult(false, "E163: There is only one file to edit");
        var wb = workbench();
        if (wb != null)
        {
            var err = wb.RunInBuffers(_args.ToList(), command);
            return err == null ? new ExResult(true) : new ExResult(false, err);
        }

        // ホストがバッファを持たないとき：エンジン内で順に開いて実行する
        foreach (var path in _args)
        {
            var existing = bufferManager.Buffers.ToList().FindIndex(b =>
                b.FilePath != null && string.Equals(Path.GetFullPath(b.FilePath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));
            if (existing >= 0) bufferManager.GoTo(existing);
            else if (File.Exists(path)) bufferManager.OpenFile(path);
            else continue;
            var res = executeHere(command);
            if (!res.Success) return res;
        }
        _index = _args.Count - 1;
        var current = bufferManager.Current.FilePath;
        return new ExResult(true, null, current != null ? VimEvent.OpenFileRequested(current) : null, TextModified: true);
    }

    /// <summary>ファイル名の並びを、作業フォルダーを基点に * ? ** を展開して絶対パスにする。</summary>
    private List<string> Expand(string arg)
    {
        var baseDir = workingDirectory()
            ?? (bufferManager.Current.FilePath is { } fp ? Path.GetDirectoryName(fp) : null)
            ?? Directory.GetCurrentDirectory();
        var result = new List<string>();
        foreach (var raw in SplitArgs(arg))
        {
            var item = raw.Replace('/', Path.DirectorySeparatorChar);
            var full = Path.IsPathRooted(item) ? item : Path.Combine(baseDir, item);
            if (!item.Contains('*') && !item.Contains('?'))
            {
                result.Add(Path.GetFullPath(full));
                continue;
            }
            bool recursive = item.Contains("**");
            var dir = Path.GetDirectoryName(full.Replace("**" + Path.DirectorySeparatorChar, "").Replace("**", "")) ?? baseDir;
            var pattern = Path.GetFileName(full);
            if (pattern == "**") pattern = "*";
            if (!Directory.Exists(dir)) continue;
            try
            {
                result.AddRange(Directory.EnumerateFiles(dir, pattern,
                    recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly).OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return result;
    }

    private static IEnumerable<string> SplitArgs(string arg)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < arg.Length; i++)
        {
            if (arg[i] == '\\' && i + 1 < arg.Length && arg[i + 1] == ' ') { sb.Append(' '); i++; continue; }
            if (char.IsWhiteSpace(arg[i]))
            {
                if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
                continue;
            }
            sb.Append(arg[i]);
        }
        if (sb.Length > 0) yield return sb.ToString();
    }
}
