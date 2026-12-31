using System.IO;
using System.Text.RegularExpressions;
using Editor.Core.Buffer;
using Editor.Core.Config;
using Editor.Core.Extensibility;
using Editor.Core.Models;

namespace Editor.Core.Engine.ExCommands;

/// <summary>
/// Handles writing, reading and closing: :w (range / &gt;&gt; / !cmd) :wa :up :sav :wq :x :q :qa :wqa :xa
/// :close :e :ene :r :file.
/// </summary>
internal class FileOpsCommands(
    BufferManager bufferManager,
    VimOptions options,
    RangeResolver? rangeResolver = null,
    Func<IEditorWorkbench?>? workbench = null,
    Func<string?>? workingDirectory = null)
{
    private static readonly Regex WriteVerb = new(@"^(?<verb>w|write|up|update|sav|saveas|wq|x|xit|exit)(?<bang>!)?(?=\s|$|>|!)", RegexOptions.Compiled);

    public bool TryHandle(string cmd, out ExResult result) => TryHandle(cmd, "", CursorPosition.Zero, out result);

    public bool TryHandle(string cmd, string range, CursorPosition cursor, out ExResult result)
    {
        var buf = bufferManager.Current;

        // :q :q! :quit :quit! — 窓（Loomo では分割か、分割が無ければタブ）を閉じる
        if (cmd is "q" or "quit")
        {
            result = buf.HasUnsavedChanges
                ? new ExResult(false, "E37: No write since last change (add ! to override)")
                : new ExResult(true, null, new WindowCloseRequestedEvent(false));
            return true;
        }
        if (cmd is "q!" or "quit!")
        {
            result = new ExResult(true, null, new WindowCloseRequestedEvent(true));
            return true;
        }

        // :clo[se][!] — 分割だけを閉じる（最後の窓は閉じない）
        if (cmd is "clo" or "close" or "clo!" or "close!")
        {
            result = new ExResult(true, null, new WindowCommandRequestedEvent(WindowCommandKind.Close));
            return true;
        }

        // :qa :qall :quitall
        if (cmd is "qa" or "qall" or "quita" or "quitall" or "qa!" or "qall!" or "quita!" or "quitall!")
        {
            bool force = cmd.EndsWith('!');
            if (!force && FirstModified() is { } name)
            {
                result = new ExResult(false, $"E162: No write since last change for buffer \"{name}\"");
                return true;
            }
            result = new ExResult(true, null, new QuitRequestedEvent(force));
            return true;
        }

        // :wqa :wqall :xa :xall — 全部書いて全部閉じる
        if (cmd is "wqa" or "wqall" or "xa" or "xall" or "wqa!" or "wqall!" or "xa!" or "xall!")
        {
            var events = new List<VimEvent>();
            var error = SaveAll(events);
            if (error != null) { result = new ExResult(false, error); return true; }
            events.Add(new QuitRequestedEvent(cmd.EndsWith('!'), AfterWrite: true));
            result = new ExResult(true) { Events = events };
            return true;
        }

        // :wa :wall
        if (cmd is "wa" or "wall" or "wa!" or "wall!")
        {
            var events = new List<VimEvent>();
            var error = SaveAll(events);
            result = error != null ? new ExResult(false, error) : new ExResult(true) { Events = events };
            return true;
        }

        if (TryHandleWrite(cmd, range, cursor, out result))
            return true;

        // :r[ead] file  :r !cmd  :0r file — その行の下（0 なら先頭）へ読み込む
        if (TryHandleRead(cmd, range, cursor, out result))
            return true;

        // :ene[w][!]
        if (cmd is "ene" or "enew" or "ene!" or "enew!")
        {
            var wb = workbench?.Invoke();
            if (wb != null)
            {
                var error = wb.NewBuffer();
                result = error != null ? new ExResult(false, error) : new ExResult(true);
                return true;
            }
            result = new ExResult(true, null, new NewTabRequestedEvent(null));
            return true;
        }

        // :f[ile] — 名前と行数
        if (cmd is "f" or "file" or "f!" or "file!")
        {
            result = new ExResult(true, FileInfo(buf, cursor));
            return true;
        }
        if (cmd.StartsWith("f ", StringComparison.Ordinal) || cmd.StartsWith("file ", StringComparison.Ordinal))
        {
            result = new ExResult(false, "E: :file {name} での改名はできません（:saveas {name} を使ってください）");
            return true;
        }

        // :e[!] [file] :edit[!] [file]
        if (cmd == "e" || cmd == "e!" || cmd == "edit" || cmd == "edit!" ||
            cmd.StartsWith("e ") || cmd.StartsWith("e! ") || cmd.StartsWith("edit ") || cmd.StartsWith("edit! "))
        {
            bool bang = cmd.StartsWith("e!") || cmd.StartsWith("edit!");
            string rest = cmd switch
            {
                _ when cmd.StartsWith("edit! ") => cmd[6..].Trim(),
                _ when cmd.StartsWith("edit ")  => cmd[5..].Trim(),
                _ when cmd.StartsWith("e! ")    => cmd[3..].Trim(),
                _ when cmd.StartsWith("e ")     => cmd[2..].Trim(),
                _ => ""
            };

            if (string.IsNullOrWhiteSpace(rest))
            {
                // :e / :e! with no argument — reload current file
                if (string.IsNullOrEmpty(buf.FilePath))
                {
                    result = new ExResult(false, "No file name");
                    return true;
                }
                if (!bang && buf.HasUnsavedChanges)
                {
                    result = new ExResult(false, "No write since last change (add ! to override)");
                    return true;
                }
                result = new ExResult(true, null, new ReloadFileRequestedEvent(bang));
                return true;
            }

            // :e [file] — 別のファイルを開く。'hidden' かホストがバッファを持つなら変更があっても離れてよい
            // （BufferManager もホストも前のバッファを残すので、内容は失われない）。
            if (!bang && !options.Hidden && workbench?.Invoke() == null && buf.HasUnsavedChanges)
            {
                result = new ExResult(false, "No write since last change (add ! to override)");
                return true;
            }
            result = new ExResult(true, null, new OpenFileRequestedEvent(Resolve(rest)));
            return true;
        }

        result = default!;
        return false;
    }

    // ── :w の仲間 ───────────────────────────────────────────────────────

    private bool TryHandleWrite(string cmd, string range, CursorPosition cursor, out ExResult result)
    {
        result = default!;
        var m = WriteVerb.Match(cmd);
        if (!m.Success) return false;
        var verb = m.Groups["verb"].Value;
        bool bang = m.Groups["bang"].Success;
        var arg = cmd[m.Length..].Trim();
        var buf = bufferManager.Current;

        // :w !cmd — 行をコマンドへ渡して出力を見せる
        if (verb is "w" or "write" && arg.StartsWith('!'))
        {
            var shell = arg[1..].Trim();
            if (shell.Length == 0) { result = new ExResult(false, "E471: Argument required"); return true; }
            var (s, e) = RangeOrAll(range, cursor, out var err);
            if (err != null) { result = new ExResult(false, err); return true; }
            var input = string.Join("\n", buf.Text.GetLines(s, e)) + "\n";
            result = new ExResult(true, null, new ShellCommandRequestedEvent(new ShellCommandRequest(
                shell, ShellCommandMode.Write, s, e, input, buf.Text.Version, workingDirectory?.Invoke(), buf.Id)));
            return true;
        }

        bool append = false;
        if (verb is "w" or "write" && arg.StartsWith(">>", StringComparison.Ordinal))
        {
            append = true;
            arg = arg[2..].Trim();
        }
        var path = arg.Length > 0 ? Resolve(arg) : null;

        if (buf.IsBinary && path == null && !append)
        {
            result = new ExResult(false, "E21: Cannot write a binary file (read-only)");
            return true;
        }

        switch (verb)
        {
            case "up" or "update":
                if (!buf.HasUnsavedChanges && path == null) { result = new ExResult(true); return true; }
                return Save(path, out result);
            case "sav" or "saveas":
                if (path == null) { result = new ExResult(false, "E471: Argument required"); return true; }
                if (!bang && File.Exists(path) && !SamePath(path, buf.FilePath))
                {
                    result = new ExResult(false, $"E13: File exists (add ! to override): {arg}");
                    return true;
                }
                result = new ExResult(true, null, new SaveRequestedEvent(path));
                return true;
            case "wq" or "x" or "xit" or "exit":
            {
                // :x は変更があるときだけ書く。書いたら、保存が済んでから閉じる（AfterWrite）。
                bool write = verb is "wq" || buf.HasUnsavedChanges || path != null;
                var events = new List<VimEvent>();
                if (write)
                {
                    if (buf.IsBinary) { result = new ExResult(false, "E21: Cannot write a binary file (read-only)"); return true; }
                    if (path == null && buf.FilePath == null) { result = new ExResult(false, "E32: No file name"); return true; }
                    events.Add(new SaveRequestedEvent(path ?? buf.FilePath));
                }
                events.Add(new WindowCloseRequestedEvent(bang, AfterWrite: write));
                result = new ExResult(true) { Events = events };
                return true;
            }
        }

        // :[range]w file / :w >> file — 範囲（全体でない）か追記は、ここで直接書く
        bool hasRange = !string.IsNullOrEmpty(range);
        if (append || (hasRange && !IsWhole(range, cursor)))
        {
            var target = path ?? buf.FilePath;
            if (target == null) { result = new ExResult(false, "E32: No file name"); return true; }
            if (!append && SamePath(target, buf.FilePath) && !bang)
            {
                result = new ExResult(false, "E140: Use ! to write partial buffer");
                return true;
            }
            if (!append && !bang && File.Exists(target) && !SamePath(target, buf.FilePath))
            {
                result = new ExResult(false, $"E13: File exists (add ! to override): {arg}");
                return true;
            }
            var (s, e) = RangeOrAll(range, cursor, out var err);
            if (err != null) { result = new ExResult(false, err); return true; }
            try
            {
                var lines = buf.Text.GetLines(s, e);
                buf.WriteLinesTo(target, lines, append);
                result = new ExResult(true, $"\"{target}\" {lines.Length}L {(append ? "appended" : "written")}");
            }
            catch (Exception ex) { result = new ExResult(false, ex.Message); }
            return true;
        }

        // 名前のあるバッファで別名へ :w — 写しを書くだけ（バッファの名前は変えない）
        if (path != null && buf.FilePath != null && !SamePath(path, buf.FilePath))
        {
            if (!bang && File.Exists(path))
            {
                result = new ExResult(false, $"E13: File exists (add ! to override): {arg}");
                return true;
            }
            try
            {
                var lines = buf.Text.GetLines(0, buf.Text.LineCount - 1);
                buf.WriteLinesTo(path, lines, append: false);
                result = new ExResult(true, $"\"{path}\" {lines.Length}L written");
            }
            catch (Exception ex) { result = new ExResult(false, ex.Message); }
            return true;
        }

        return Save(path, out result);
    }

    private bool Save(string? path, out ExResult result)
    {
        var buf = bufferManager.Current;
        var targetPath = path ?? buf.FilePath;
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            // Delegate unnamed-buffer saves to UI so it can prompt with SaveFileDialog.
            result = new ExResult(true, null, new SaveRequestedEvent(null));
            return true;
        }
        result = new ExResult(true, $"\"{targetPath}\" written", new SaveRequestedEvent(targetPath));
        return true;
    }

    private string? SaveAll(List<VimEvent> events)
    {
        var wb = workbench?.Invoke();
        if (wb != null)
            return wb.SaveAll(onlyModified: true);

        // ホストがバッファを持たないとき：今のバッファはホストの保存へ、ほかはここで書く
        foreach (var b in bufferManager.Buffers)
        {
            if (!b.HasUnsavedChanges || b.IsBinary) continue;
            if (ReferenceEquals(b, bufferManager.Current))
            {
                events.Add(new SaveRequestedEvent(b.FilePath));
                continue;
            }
            if (b.FilePath == null) return $"E141: No file name for buffer {b.Id}";
            try { b.Save(); }
            catch (Exception ex) { return ex.Message; }
        }
        return null;
    }

    private string? FirstModified()
    {
        var wb = workbench?.Invoke();
        if (wb != null)
            return wb.Buffers.FirstOrDefault(b => b.IsModified)?.Name;
        return bufferManager.Buffers.FirstOrDefault(b => b.HasUnsavedChanges)?.Name;
    }

    // ── :r ──────────────────────────────────────────────────────────────

    private bool TryHandleRead(string cmd, string range, CursorPosition cursor, out ExResult result)
    {
        result = default!;
        string arg;
        if (cmd is "r" or "read") arg = "";
        else if (cmd.StartsWith("r ", StringComparison.Ordinal) || cmd.StartsWith("r!", StringComparison.Ordinal)) arg = cmd[1..].Trim();
        else if (cmd.StartsWith("read ", StringComparison.Ordinal) || cmd.StartsWith("read!", StringComparison.Ordinal)) arg = cmd[4..].Trim();
        else return false;

        var buf = bufferManager.Current;
        int after = cursor.Line;
        if (!string.IsNullOrEmpty(range) && rangeResolver != null)
        {
            if (range == "0") after = RangeResolver.BeforeFirstLine;
            else if (!rangeResolver.TryResolve(range, cursor, out _, out after, out var err, out _))
            {
                result = new ExResult(false, err);
                return true;
            }
        }

        if (arg.StartsWith('!'))
        {
            var shell = arg[1..].Trim();
            if (shell.Length == 0) { result = new ExResult(false, "E471: Argument required"); return true; }
            result = new ExResult(true, null, new ShellCommandRequestedEvent(new ShellCommandRequest(
                shell, ShellCommandMode.Read, after, after, null, buf.Text.Version, workingDirectory?.Invoke(), buf.Id)));
            return true;
        }

        var path = arg.Length > 0 ? Resolve(arg) : buf.FilePath;
        if (path == null) { result = new ExResult(false, "E32: No file name"); return true; }
        if (!File.Exists(path)) { result = new ExResult(false, $"E484: Can't open file {arg}"); return true; }
        try
        {
            var bytes = File.ReadAllBytes(path);
            var enc = VimBuffer.GetEncoding(VimBuffer.DetectEncoding(bytes));
            int bom = VimBuffer.GetBomLength(bytes, enc);
            var text = enc.GetString(bytes, bom, bytes.Length - bom);
            text = text.Replace("\r\n", "\n").Replace('\r', '\n');
            if (text.EndsWith('\n')) text = text[..^1];
            var lines = text.Split('\n');
            buf.Text.InsertLines(after, lines);
            int first = after + 1;
            result = new ExResult(true, $"\"{path}\" {lines.Length}L", TextModified: true)
            {
                Cursor = new CursorPosition(first, SubstituteCommands.FirstNonBlank(lines[0])),
            };
        }
        catch (Exception ex) { result = new ExResult(false, ex.Message); }
        return true;
    }

    // ── 補助 ────────────────────────────────────────────────────────────

    private (int Start, int End) RangeOrAll(string range, CursorPosition cursor, out string? error)
    {
        error = null;
        var lastLine = Math.Max(0, bufferManager.Current.Text.LineCount - 1);
        if (string.IsNullOrEmpty(range) || rangeResolver == null) return (0, lastLine);
        return rangeResolver.TryResolve(range, cursor, out var s, out var e, out error, out _) ? (s, e) : (0, 0);
    }

    private bool IsWhole(string range, CursorPosition cursor)
    {
        if (range == "%") return true;
        if (rangeResolver == null) return false;
        return rangeResolver.TryResolve(range, cursor, out var s, out var e, out _, out _)
            && s == 0 && e == bufferManager.Current.Text.LineCount - 1;
    }

    private string Resolve(string path)
    {
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        if (Path.IsPathRooted(path)) return path;
        var baseDir = workingDirectory?.Invoke()
            ?? (bufferManager.Current.FilePath is { } fp ? Path.GetDirectoryName(fp) : null)
            ?? Directory.GetCurrentDirectory();
        return Path.GetFullPath(Path.Combine(baseDir, path));
    }

    private static bool SamePath(string? a, string? b) =>
        a != null && b != null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private static string FileInfo(VimBuffer buf, CursorPosition cursor)
    {
        var name = buf.FilePath ?? "[No Name]";
        var modified = buf.HasUnsavedChanges ? " [Modified]" : "";
        int lines = buf.Text.LineCount;
        int percent = lines == 0 ? 0 : (cursor.Line + 1) * 100 / lines;
        return $"\"{name}\"{modified} {lines} line{(lines == 1 ? "" : "s")} --{percent}%--";
    }
}
