using Editor.Core.Engine;
using Editor.Core.Models;

namespace Editor.Core.Navigation;

/// <summary>画面内ジャンプの札の種類（PeasyMotion・EasyMotion と同じ 3 つ）。</summary>
public enum JumpLabelKind
{
    /// <summary>画面に見えている単語の頭すべて。選ぶとそこへ飛ぶ。</summary>
    Word,
    /// <summary>同じ札で、選ぶとキャレットからそこまでを選択する。</summary>
    WordSelect,
    /// <summary>今の行の単語の頭だけ。</summary>
    LineWord,
}

/// <summary>画面内ジャンプの札 1 枚。</summary>
public readonly record struct JumpLabel(CursorPosition Position, string Text);

/// <summary>
/// 画面内ジャンプ（PeasyMotion・AceJump・EasyMotion）の札を決める純ロジック。
/// 飛び先は語（英数字・かな漢字など）の頭。記号の並び（<c>///</c>・<c>&lt;b&gt;</c>）まで数えると札で本文が埋まって読めない
/// （実機で確認）ので外し、記号だけの行（<c>}</c> など）は最初の文字を飛び先にする＝どの行へも飛べる。
/// 札はキャレットに近い先から、押しやすいキーの順に配る。候補がキーの数より多ければ全部 2 文字の札にする
/// （1 文字目を打つと候補が絞られる）。同じ行で前の札と重なる位置の飛び先は落とす。
/// </summary>
internal static class JumpLabels
{
    /// <summary>札に使うキー（PeasyMotion の既定と同じ並び：ホームポジションから）。</summary>
    public const string DefaultKeys = "asdghklqwertyuiopzxcvbnmfj";

    /// <summary>1 行の中の語の頭。語が 1 つも無い行（記号だけ）は最初の空白でない文字。</summary>
    public static IEnumerable<int> WordStarts(string text)
    {
        bool any = false;
        for (int c = 0; c < text.Length; c++)
        {
            if (char.IsLowSurrogate(text[c])) continue;
            if (MotionEngine.CharClass(text[c]) != 2) continue;
            if (c == 0 || MotionEngine.CharClass(text[c - 1]) != 2)
            {
                any = true;
                yield return c;
            }
        }
        if (!any)
            for (int c = 0; c < text.Length; c++)
                if (!char.IsWhiteSpace(text[c])) { yield return c; break; }
    }

    /// <summary>飛び先に札を配る。キャレットの位置そのものは飛び先にしない。キーの数の 2 乗を超えた分は札を付けない。</summary>
    public static IReadOnlyList<JumpLabel> Assign(IEnumerable<CursorPosition> targets, CursorPosition caret, string keys = DefaultKeys)
    {
        var all = targets.Where(t => t != caret).Distinct().ToList();
        if (all.Count == 0 || keys.Length == 0)
            return [];
        // 札の長さを決めてから、同じ行で前の札に重なる飛び先を落とす（1 文字で足りるならそれを使う）。
        var spaced = WithoutOverlaps(all, 1);
        int width = 1;
        if (spaced.Count > keys.Length)
        {
            spaced = WithoutOverlaps(all, 2);
            width = 2;
        }

        var ordered = spaced
            .OrderBy(t => Math.Abs(t.Line - caret.Line))
            .ThenBy(t => t.Line)   // 同じ距離なら上の行を先に
            .ThenBy(t => t.Line == caret.Line ? Math.Abs(t.Column - caret.Column) : t.Column)
            .ToList();

        var labels = new List<JumpLabel>(ordered.Count);
        if (width == 1)
        {
            for (int i = 0; i < ordered.Count; i++)
                labels.Add(new JumpLabel(ordered[i], keys[i].ToString()));
            return labels;
        }

        int max = keys.Length * keys.Length;
        for (int i = 0; i < ordered.Count && i < max; i++)
            labels.Add(new JumpLabel(ordered[i], $"{keys[i / keys.Length]}{keys[i % keys.Length]}"));
        return labels;
    }

    private static List<CursorPosition> WithoutOverlaps(List<CursorPosition> targets, int width)
    {
        var kept = new List<CursorPosition>(targets.Count);
        foreach (var t in targets.OrderBy(t => t.Line).ThenBy(t => t.Column))
        {
            if (kept.Count > 0 && kept[^1].Line == t.Line && t.Column < kept[^1].Column + width + 1) continue;  // 札の幅＋1 字のすき間
            kept.Add(t);
        }
        return kept;
    }

    /// <summary>打った文字で札を絞る。<paramref name="typed"/> と札が一致すればその札を <paramref name="hit"/> に返す。</summary>
    public static IReadOnlyList<JumpLabel> Filter(IReadOnlyList<JumpLabel> labels, string typed, out JumpLabel? hit)
    {
        hit = null;
        var rest = new List<JumpLabel>();
        foreach (var label in labels)
        {
            if (!label.Text.StartsWith(typed, StringComparison.Ordinal)) continue;
            if (label.Text.Length == typed.Length) { hit = label; return [label]; }
            rest.Add(label);
        }
        return rest;
    }

    /// <summary>Visual Studio の PeasyMotion のコマンド名（<c>:vsc ツール.InvokePeasyMotion</c> など）を札の種類に直す。
    /// VsVim と共用の .vimrc をそのまま読めるように。知らない名前は null。</summary>
    public static JumpLabelKind? FromPeasyMotionCommand(string command)
    {
        var name = command.Trim();
        int dot = name.IndexOf('.');
        if (dot >= 0) name = name[(dot + 1)..];   // 「ツール.」「Tools.」（表示言語で違う）を外す
        return name.ToLowerInvariant() switch
        {
            "invokepeasymotion" => JumpLabelKind.Word,
            "invokepeasymotiontextselect" => JumpLabelKind.WordSelect,
            "invokepeasymotionlinejumptowordbegining" or "invokepeasymotionlinejumptowordbeginning" => JumpLabelKind.LineWord,
            _ => null,
        };
    }
}
