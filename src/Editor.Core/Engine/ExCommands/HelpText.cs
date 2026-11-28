using System.Text;

namespace Editor.Core.Engine.ExCommands;

/// <summary>:help の中身。このエディタで使える Ex コマンドの一覧と、1 つずつの説明。</summary>
public static class HelpText
{
    public sealed record Entry(string Names, string Usage, string Summary);

    public static IReadOnlyList<(string Section, Entry[] Entries)> Sections { get; } =
    [
        ("範囲", [
            new("range", ":{範囲}{コマンド}", "1,5 / . / $ / % / 'a / '<,'> / /pat/ / ?pat? / \\/ \\? \\& / +N -N / ; （; は次のアドレスの基点を進める）"),
            new(":N", ":{行}", "その行へ移る（:$ は最後の行、:'a はマーク a の行）"),
        ]),
        ("ファイル", [
            new("w write", ":[範囲]w[!] [>>] [file]  :w !cmd", "書く。範囲付きは一部を書く（自分のファイルへは !）、>> は追記、!cmd は行をコマンドへ渡す"),
            new("wa wall", ":wa", "変更のあるバッファを全部書く"),
            new("up update", ":up", "変更があるときだけ書く"),
            new("sav saveas", ":sav[!] file", "別名で書き、以後はそのファイルを編集する"),
            new("wq x xit exit", ":wq / :x", "書いて閉じる（:x は変更があるときだけ書く）"),
            new("q quit", ":q[!]", "窓を閉じる（分割が無ければタブ）。! は変更を捨てる"),
            new("qa qall wqa xa", ":qa[!] / :wqa / :xa", "全部閉じる。:wqa / :xa は全部書いてから"),
            new("clo close", ":clo", "分割を閉じる（最後の窓は閉じない）"),
            new("e edit", ":e[!] [file]", "ファイルを開く。引数なしは読み直し"),
            new("ene enew", ":ene", "新しい空のバッファ"),
            new("r read", ":[行]r file / :r !cmd", "その行の下へ読み込む（:0r は先頭へ）"),
            new("f file", ":f", "ファイル名・行数・位置を表示"),
        ]),
        ("行の編集", [
            new("d delete", ":[範囲]d [x] [count]", "行を消す（x はレジスタ）"),
            new("y yank", ":[範囲]y [x] [count]", "行をヤンク"),
            new("pu put", ":[行]pu[!] [x]", "レジスタを行として下（! は上）へ貼る"),
            new("j join", ":[範囲]j[!] [count]", "行をつなぐ（! は空白を足さない）"),
            new("> <", ":[範囲]> [count]", "字下げを増やす／減らす（>> で 2 段）"),
            new("m move", ":[範囲]m {行}", "行を動かす（:m0 で先頭へ）"),
            new("t co copy", ":[範囲]t {行}", "行を写す（:t. で複製）"),
            new("p # nu l", ":[範囲]p / :# / :l", "行を表示（# は行番号付き、l は見えない文字も）"),
            new("k mark", ":[行]k{a-z}", "マークを置く"),
            new("normal", ":[範囲]norm[al][!] {keys}", "各行で Normal モードのキーを実行"),
            new("center right left", ":[範囲]ce [幅]", "行を中央・右・左へそろえる"),
            new("sort", ":[範囲]sort[!] [i n r u] [/pat/]", "並べ替え"),
            new("retab", ":[範囲]retab[!] [N]", "タブと空白を変換"),
            new("!", ":[範囲]!cmd", "範囲を外部コマンドに通して置き換える（範囲なしは実行して出力を表示）"),
        ]),
        ("置換・一括", [
            new("s substitute", ":[範囲]s/pat/rep/[cegiInp#lr] [count]", "置換。区切りは英数字以外なら何でも。rep の & \\0 \\1-\\9 ~ \\r \\t \\u \\U \\l \\L \\E \\= が使える"),
            new("& && ~", ":& / :&& / :~", "前回の置換を繰り返す（&& はフラグも、~ は最後の検索パターンで）"),
            new("g global v vglobal", ":[範囲]g/pat/{cmd}", "一致する（:v は一致しない）行ごとに {cmd} を実行（既定は :p）"),
        ]),
        ("バッファ・窓・タブ", [
            new("ls buffers files", ":ls", "バッファの一覧"),
            new("b buffer", ":b {N|名前|#}", "そのバッファへ"),
            new("bn bp bf bl", ":bn / :bp / :bf / :bl", "次・前・最初・最後のバッファ"),
            new("bd bdelete", ":bd[!] [N|名前]", "バッファを閉じる"),
            new("bufdo windo tabdo", ":bufdo {cmd}", "全バッファで {cmd} を実行"),
            new("sp split vs vsplit new vnew", ":sp [file] / :vs [file]", "分割（:vertical split も可）"),
            new("on only", ":on", "ほかの分割を閉じる"),
            new("wincmd", ":winc {h j k l w W p t b s v c o x r = + - < > _ |}", "Ctrl-W と同じ窓の操作"),
            new("res resize", ":res [+-]N / :vert res [+-]N", "窓の高さ（幅）を変える"),
            new("tabnew tabe tabn tabp tabc", ":tabnew [file] / :tabn / :tabp / :tabc", "タブ"),
        ]),
        ("引数リスト", [
            new("args", ":args [files]", "引数リストを表示・設定（* ? ** を展開）"),
            new("n next N prev", ":n / :N / :wn", "次・前のファイル（:wn は書いてから）"),
            new("first last argument", ":fir / :la / :argu N", "最初・最後・N 番目"),
            new("argadd argdelete argdo", ":arga files / :argd pat / :argdo {cmd}", "追加・削除・全部で実行"),
        ]),
        ("quickfix", [
            new("grep vimgrep", ":grep pat [glob] / :vimgrep /pat/ [glob]", "ワークスペースを検索して一覧へ"),
            new("copen cclose", ":copen / :cclose", "一覧を開く・閉じる"),
            new("cn cp cc", ":cn / :cp / :cc [N]", "次・前・N 番目の結果へ"),
            new("cfirst clast cnfile cpfile", ":cfir / :cla / :cnf / :cpf", "最初・最後・次のファイル・前のファイル"),
            new("colder cnewer", ":col / :cnew", "前・次の検索結果"),
            new("cdo cfdo", ":cdo {cmd} / :cfdo {cmd}", "結果ごと・ファイルごとに {cmd}"),
            new("greplace creplace", ":greplace /pat/rep/ / :creplace rep", "検索結果をまとめて置換"),
            new("lopen lnext lvimgrep", ":lopen / :ln / :lp / :ll / :lvimgrep /pat/", "location list（今のファイル）"),
        ]),
        ("その他", [
            new("set", ":set opt / :set opt=val / :set opt?", "オプション"),
            new("setf filetype", ":setf {type} / :set ft={type} / :filetype", "言語（色分け）を切り替える"),
            new("hi highlight", ":hi {group} guifg=# guibg=# gui=… / :hi clear / :hi link", "色を上書き"),
            new("map nmap noremap", ":nnoremap {lhs} {rhs}", "キーの割り当て"),
            new("command", ":command[!] [-nargs= -range -bang] Name {cmd}", "コマンドを定義（:delcommand / :comclear）"),
            new("let unlet echo execute call", ":let g:x = 1 / :unlet x / :echo expr / :exe \"cmd\"", "Vim script の変数と実行"),
            new("source", ":so file", "Vim script を読み込む"),
            new("undo redo earlier later", ":u / :red / :earlier 10s", "取り消し・やり直し"),
            new("marks registers jumps changes", ":marks / :reg / :ju / :changes", "一覧"),
            new("noh", ":noh", "検索の強調を消す"),
            new("cd pwd", ":cd [dir] / :pwd", "このエディタの作業フォルダー（相対パスの基点）"),
            new("messages", ":messages / :messages clear", "これまでのメッセージ"),
            new("history", ":his [:/]", "履歴"),
            new("silent", ":sil[ent][!] {cmd}", "メッセージを出さずに（! はエラーも）"),
            new("startinsert stopinsert", ":star[!] / :stopi", "Insert モードへ入る・出る"),
            new("terminal", ":term [cmd]", "ターミナルを開く（:terms :termnext :termprev :termselect :termclose）"),
            new("mksession", ":mks[!] [file]", "開いているファイルを Vim script に書き出す"),
            new("Format Rename Symbols", ":Format / :Rename name / :Symbols", "LSP"),
            new("Git", ":Git blame|status|diff|log|commit|push|pull", "Git"),
        ]),
    ];

    public static string Format(string topic)
    {
        topic = topic.Trim().TrimStart(':');
        if (topic.Length == 0)
        {
            var sb = new StringBuilder("使えるコマンド（:help {名前} で説明）");
            foreach (var (section, entries) in Sections)
            {
                sb.Append("\n\n").Append(section);
                foreach (var e in entries)
                    sb.Append("\n  ").Append(e.Usage.PadRight(42)).Append(' ').Append(e.Summary);
            }
            return sb.ToString();
        }

        var hits = Sections.SelectMany(s => s.Entries)
            .Where(e => e.Names.Split(' ').Any(n => n.Equals(topic, StringComparison.Ordinal)))
            .ToList();
        if (hits.Count == 0)
            hits = Sections.SelectMany(s => s.Entries)
                .Where(e => e.Names.Split(' ').Any(n => n.StartsWith(topic, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        if (hits.Count == 0) return "";
        return string.Join("\n", hits.Select(e => $"{e.Usage}\n  {e.Summary}"));
    }
}
