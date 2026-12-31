using System.Text;
using System.Text.RegularExpressions;
using Editor.Core.Buffer;
using Editor.Core.Extensibility;
using Editor.Core.Models;

namespace Editor.Core.Engine.ExCommands;

/// <summary>
/// バッファと窓：:ls :b :bn :bp :bf :bl :bd :bw :badd と :only :wincmd :resize。
/// ホストが <see cref="IEditorWorkbench"/> を渡していればその一覧（Loomo ならエディタのタブ）を相手にし、
/// 無ければエンジン内の <see cref="BufferManager"/> を使う。窓の操作はイベントでホストへ頼む。
/// </summary>
internal class BufferWindowCommands(BufferManager bufferManager, Func<IEditorWorkbench?> workbench)
{
    private static readonly Regex Verb = new(
        @"^(?<verb>ls|buffers|files|buffer|bu|b|bnext|bn|bNext|bN|bprevious|bprev|bp|bfirst|bf|brewind|br|blast|bl|bdelete|bd|bwipeout|bw|bunload|bun|badd|bad|only|on|wincmd|winc|resize|res)(?<bang>!)?(?=$|\s|\d|[#%+\-])",
        RegexOptions.Compiled);

    public bool TryHandle(string cmd, string range, bool vertical, out ExResult result)
    {
        result = default!;
        var m = Verb.Match(cmd);
        if (!m.Success) return false;
        var verb = m.Groups["verb"].Value;
        bool bang = m.Groups["bang"].Success;
        var arg = cmd[m.Length..].Trim();
        int rangeCount = int.TryParse(range, out var rc) ? rc : 0;

        switch (verb)
        {
            case "ls" or "buffers" or "files":
                result = new ExResult(true, FormatList(bang));
                return true;

            case "buffer" or "bu" or "b":
                result = arg.Length == 0 && rangeCount == 0
                    ? new ExResult(true, FormatCurrent())
                    : Activate(rangeCount > 0 ? rangeCount.ToString() : arg);
                return true;

            case "bnext" or "bn":
                result = Step(+1, CountArg(arg, rangeCount));
                return true;
            case "bNext" or "bN" or "bprevious" or "bprev" or "bp":
                result = Step(-1, CountArg(arg, rangeCount));
                return true;
            case "bfirst" or "bf" or "brewind" or "br":
                result = ActivateIndex(0);
                return true;
            case "blast" or "bl":
                result = ActivateIndex(int.MaxValue);
                return true;

            case "bdelete" or "bd" or "bwipeout" or "bw" or "bunload" or "bun":
                result = Delete(arg.Length > 0 ? arg : rangeCount > 0 ? rangeCount.ToString() : "", bang);
                return true;

            case "badd" or "bad":
                result = arg.Length == 0
                    ? new ExResult(false, "E471: Argument required")
                    : new ExResult(true, null, new OpenFileRequestedEvent(arg));
                return true;

            case "only" or "on":
                result = new ExResult(true, null, new WindowCommandRequestedEvent(WindowCommandKind.Only));
                return true;

            case "wincmd" or "winc":
                result = WinCmd(arg, rangeCount);
                return true;

            case "resize" or "res":
                result = Resize(arg, vertical);
                return true;
        }
        return false;
    }

    // ── 一覧 ──

    private sealed record Entry(int Number, string Name, bool Modified, bool Current, bool Alternate, int Line);

    private List<Entry> Entries()
    {
        var wb = workbench();
        if (wb != null)
            return wb.Buffers.Select(b => new Entry(b.Number, b.FilePath ?? b.Name, b.IsModified, b.IsCurrent, b.IsAlternate, b.Line)).ToList();
        var list = new List<Entry>();
        var bufs = bufferManager.Buffers;
        for (int i = 0; i < bufs.Count; i++)
        {
            var b = bufs[i];
            list.Add(new Entry(i + 1, b.FilePath ?? b.Name, b.HasUnsavedChanges,
                i == bufferManager.CurrentIndex, i == bufferManager.AlternateIndex, 0));
        }
        return list;
    }

    private string FormatList(bool all)
    {
        var sb = new StringBuilder();
        foreach (var e in Entries())
        {
            if (sb.Length > 0) sb.Append('\n');
            var flags = (e.Current ? "%a" : e.Alternate ? "# " : "  ") + (e.Modified ? " +" : "  ");
            sb.Append($"{e.Number,3} {flags} \"{e.Name}\"");
            if (e.Line > 0) sb.Append($"  line {e.Line}");
        }
        _ = all;
        return sb.Length == 0 ? "(no buffers)" : sb.ToString();
    }

    private string FormatCurrent()
    {
        var cur = Entries().FirstOrDefault(e => e.Current);
        return cur == null ? "" : $"{cur.Number} \"{cur.Name}\"";
    }

    // ── 切り替え ──

    private ExResult Activate(string arg)
    {
        var entries = Entries();
        if (!TryFind(entries, arg, out var target, out var error)) return new ExResult(false, error);
        return ActivateNumber(target!.Number, entries);
    }

    private static bool TryFind(List<Entry> entries, string arg, out Entry? target, out string? error)
    {
        target = null;
        error = null;
        if (arg == "%") { target = entries.FirstOrDefault(e => e.Current); }
        else if (arg == "#")
        {
            target = entries.FirstOrDefault(e => e.Alternate);
            if (target == null) { error = "E23: No alternate file"; return false; }
        }
        else if (int.TryParse(arg, out var n))
        {
            target = entries.FirstOrDefault(e => e.Number == n);
            if (target == null) { error = $"E86: Buffer {n} does not exist"; return false; }
        }
        else
        {
            // 名前の一部で探す。ファイル名が丸ごと一致するものを優先、複数なら E93
            var exact = entries.Where(e => string.Equals(System.IO.Path.GetFileName(e.Name), arg, StringComparison.OrdinalIgnoreCase)).ToList();
            var partial = exact.Count > 0 ? exact
                : entries.Where(e => e.Name.Contains(arg, StringComparison.OrdinalIgnoreCase)).ToList();
            if (partial.Count == 0) { error = $"E94: No matching buffer for {arg}"; return false; }
            if (partial.Count > 1) { error = $"E93: More than one match for {arg}"; return false; }
            target = partial[0];
        }
        if (target == null) { error = "E86: Buffer does not exist"; return false; }
        return true;
    }

    private ExResult ActivateNumber(int number, List<Entry> entries)
    {
        var wb = workbench();
        if (wb != null)
        {
            var err = wb.ActivateBuffer(number);
            return err == null ? new ExResult(true) : new ExResult(false, err);
        }
        int index = entries.FindIndex(e => e.Number == number);
        if (index < 0) return new ExResult(false, $"E86: Buffer {number} does not exist");
        bufferManager.GoTo(index);
        var path = bufferManager.Current.FilePath;
        return new ExResult(true, null, path != null ? new OpenFileRequestedEvent(path) : null);
    }

    private ExResult ActivateIndex(int index)
    {
        var entries = Entries();
        if (entries.Count == 0) return new ExResult(false, "E85: There is no listed buffer");
        var target = entries[Math.Clamp(index, 0, entries.Count - 1)];
        return ActivateNumber(target.Number, entries);
    }

    private ExResult Step(int direction, int count)
    {
        var entries = Entries();
        if (entries.Count <= 1) return new ExResult(true);
        int cur = Math.Max(0, entries.FindIndex(e => e.Current));
        int next = ((cur + direction * count) % entries.Count + entries.Count) % entries.Count;
        return ActivateNumber(entries[next].Number, entries);
    }

    private static int CountArg(string arg, int rangeCount) =>
        int.TryParse(arg, out var n) && n > 0 ? n : rangeCount > 0 ? rangeCount : 1;

    // ── :bd ──

    private ExResult Delete(string arg, bool force)
    {
        var entries = Entries();
        var targets = new List<Entry>();
        if (arg.Length == 0)
        {
            var cur = entries.FirstOrDefault(e => e.Current);
            if (cur != null) targets.Add(cur);
        }
        else
        {
            foreach (var part in arg.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var range = Regex.Match(part, @"^(\d+)-(\d+)$");
                if (range.Success)
                {
                    int a = int.Parse(range.Groups[1].Value), b = int.Parse(range.Groups[2].Value);
                    targets.AddRange(entries.Where(e => e.Number >= a && e.Number <= b));
                    continue;
                }
                if (!TryFind(entries, part, out var t, out var err)) return new ExResult(false, err);
                targets.Add(t!);
            }
        }
        if (!force && targets.FirstOrDefault(t => t.Modified) is { } dirty)
            return new ExResult(false, $"E89: No write since last change for buffer {dirty.Number} (add ! to override)");

        var wb = workbench();
        if (wb != null)
        {
            foreach (var t in targets.OrderByDescending(t => t.Number))
            {
                var err = wb.CloseBuffer(t.Current ? null : t.Number, force);
                if (err != null) return new ExResult(false, err);
            }
            return new ExResult(true, targets.Count > 1 ? $"{targets.Count} buffers deleted" : null);
        }

        foreach (var t in targets.OrderByDescending(t => t.Number))
        {
            int index = entries.FindIndex(e => e.Number == t.Number);
            if (!bufferManager.CloseBuffer(index))
                return new ExResult(false, "E90: Cannot unload last buffer");
        }
        var path = bufferManager.Current.FilePath;
        return new ExResult(true, targets.Count > 1 ? $"{targets.Count} buffers deleted" : null,
            path != null ? new OpenFileRequestedEvent(path) : null);
    }

    // ── 窓 ──

    private static ExResult WinCmd(string arg, int count)
    {
        if (arg.Length == 0) return new ExResult(false, "E471: Argument required");
        var key = arg.Split(' ', 2)[0];
        var rest = arg.Length > key.Length ? arg[key.Length..].Trim() : "";
        int n = int.TryParse(rest, out var c) ? c : count;
        VimEvent? evt = key switch
        {
            "h" => new WindowNavRequestedEvent(WindowNavDir.Left),
            "j" => new WindowNavRequestedEvent(WindowNavDir.Down),
            "k" => new WindowNavRequestedEvent(WindowNavDir.Up),
            "l" => new WindowNavRequestedEvent(WindowNavDir.Right),
            "w" => new WindowNavRequestedEvent(WindowNavDir.Next),
            "W" => new WindowNavRequestedEvent(WindowNavDir.Prev),
            "p" => new WindowCommandRequestedEvent(WindowCommandKind.PreviousWindow),
            "t" => new WindowCommandRequestedEvent(WindowCommandKind.TopWindow),
            "b" => new WindowCommandRequestedEvent(WindowCommandKind.BottomWindow),
            "s" or "S" => new SplitRequestedEvent(false),
            "v" => new SplitRequestedEvent(true),
            "n" => new SplitRequestedEvent(false, null),
            "c" => new WindowCommandRequestedEvent(WindowCommandKind.Close),
            "q" => new WindowCloseRequestedEvent(false),
            "o" => new WindowCommandRequestedEvent(WindowCommandKind.Only),
            "x" => new WindowCommandRequestedEvent(WindowCommandKind.Exchange, n),
            "r" or "R" => new WindowCommandRequestedEvent(WindowCommandKind.Rotate, key == "R" ? -1 : 1),
            "T" => new WindowCommandRequestedEvent(WindowCommandKind.MoveToNewTab),
            "=" => new WindowCommandRequestedEvent(WindowCommandKind.Equalize),
            "+" => new WindowCommandRequestedEvent(WindowCommandKind.IncreaseHeight, Math.Max(1, n)),
            "-" => new WindowCommandRequestedEvent(WindowCommandKind.DecreaseHeight, Math.Max(1, n)),
            ">" => new WindowCommandRequestedEvent(WindowCommandKind.IncreaseWidth, Math.Max(1, n)),
            "<" => new WindowCommandRequestedEvent(WindowCommandKind.DecreaseWidth, Math.Max(1, n)),
            "_" => new WindowCommandRequestedEvent(WindowCommandKind.SetHeight, n),
            "|" => new WindowCommandRequestedEvent(WindowCommandKind.SetWidth, n),
            _ => null,
        };
        return evt == null ? new ExResult(false, $"E: :wincmd {key} は使えません") : new ExResult(true, null, evt);
    }

    private static ExResult Resize(string arg, bool vertical)
    {
        if (arg.Length == 0)
            return new ExResult(true, null, new WindowCommandRequestedEvent(
                vertical ? WindowCommandKind.SetWidth : WindowCommandKind.SetHeight, 0));   // 0 = 最大
        var m = Regex.Match(arg, @"^([+-]?)(\d+)$");
        if (!m.Success) return new ExResult(false, $"E475: Invalid argument: {arg}");
        int n = int.Parse(m.Groups[2].Value);
        var kind = m.Groups[1].Value switch
        {
            "+" => vertical ? WindowCommandKind.IncreaseWidth : WindowCommandKind.IncreaseHeight,
            "-" => vertical ? WindowCommandKind.DecreaseWidth : WindowCommandKind.DecreaseHeight,
            _ => vertical ? WindowCommandKind.SetWidth : WindowCommandKind.SetHeight,
        };
        return new ExResult(true, null, new WindowCommandRequestedEvent(kind, n));
    }
}
