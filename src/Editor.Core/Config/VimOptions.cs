namespace Editor.Core.Config;

public class VimOptions
{
    // Display
    public bool Number { get; set; } = true;
    public bool RelativeNumber { get; set; } = false;
    public bool CursorLine { get; set; } = true;
    public bool Wrap { get; set; } = false;
    public int ScrollOff { get; set; } = 0;
    public bool ShowMode { get; set; } = true;
    public bool ShowCmd { get; set; } = true;

    // Editing
    public int TabStop { get; set; } = 2;
    public int ShiftWidth { get; set; } = 2;
    public bool ExpandTab { get; set; } = true;
    public bool AutoIndent { get; set; } = true;
    public bool SmartIndent { get; set; } = true;
    public bool Pairs { get; set; } = false;
    public int TextWidth { get; set; } = 79;

    // Search
    public bool IgnoreCase { get; set; } = true;
    public bool SmartCase { get; set; } = true;
    public bool HlSearch { get; set; } = true;
    public bool IncrSearch { get; set; } = true;
    public bool IncCommand { get; set; } = true;
    public bool WrapScan { get; set; } = true;

    // Appearance
    public string ColorScheme { get; set; } = "dracula";
    public string FontFamily { get; set; } = "Cascadia Code";
    public double FontSize { get; set; } = 14;
    public bool Syntax { get; set; } = true;
    public bool List { get; set; } = false;
    public bool Spell { get; set; } = false;
    public string ListChars { get; set; } = "tab:→ ,trail:·,eol:¶";

    // Highlight full-width (ideographic) spaces and trailing whitespace — both are easy to
    // miss visually and a common source of bugs. On by default.
    public bool HighlightWhitespace { get; set; } = true;

    // Column guide
    public int ColorColumn { get; set; } = 0;

    // Indent guides
    public bool IndentGuides { get; set; } = false;

    // 括弧のペアを結ぶ縦線（開き括弧の行から閉じ括弧の行まで）。カーソルのいるブロックは強調。
    public bool BracketGuides { get; set; } = true;

    // 連動編集: HTML/XML/XAML/JSX のタグ名を挿入モードで書き換えると、対になるタグ名も追従する。
    public bool LinkedEditing { get; set; } = true;

    // Color preview
    public bool ColorPreview { get; set; } = true;

    // File format (line endings)
    public string FileFormat { get; set; } = "unix"; // "unix" (\n), "dos" (\r\n), "mac" (\r)

    // File encoding
    public string FileEncoding { get; set; } = "utf-8";

    // Scrollbar
    public bool Scrollbar { get; set; } = true;

    // Paste mode
    public bool Paste { get; set; } = false;
    public string PasteToggle { get; set; } = "";

    // Minimap
    public bool Minimap { get; set; } = false;

    // 行番号の右の折りたたみ印（▶/▼）の列。行番号を出している間は既定で幅を取る。
    // 差分の左右表示のように折りたたまない画面では切って本文に回す（`set nofoldcolumn` / `set foldcolumn=0`）。
    public bool FoldColumn { get; set; } = true;

    // LSP Inlay Hints
    public bool InlayHints { get; set; } = false;

    // LSP Semantic Tokens
    public bool SemanticTokens { get; set; } = false;

    // LSP Breadcrumb (symbol path shown in a clickable bar above the editor)
    public bool Breadcrumb { get; set; } = true;

    /// <summary>スクロールしても、画面の一番上の行を含む宣言（クラス・メソッド……）の見出し行を上に残す
    /// （Rider の Sticky Lines・VS Code の Sticky Scroll）。最大 <see cref="StickyLinesMax"/> 行。</summary>
    public bool StickyLines { get; set; } = true;

    /// <summary>見出し行の最大の行数。</summary>
    public const int StickyLinesMax = 3;

    /// <summary>3 行以上動くスクロールを滑らかにする（VS Code の Smooth Scrolling）。Vim の <c>smoothscroll</c>（折り返し行を画面の行単位で
    /// 送る）とは別物なので名前を分けた。既定は切（ホストが入れる）。</summary>
    public bool ScrollAnimation { get; set; } = false;

    /// <summary>括弧を入れ子の深さで色分けする（VS Code の Bracket Pair Colorization・Rider の Rainbow Brackets）。</summary>
    public bool RainbowBrackets { get; set; } = true;

    /// <summary>ヤンクした範囲を一瞬光らせる（Neovim の highlight_on_yank・IdeaVim の highlightedyank）。</summary>
    public bool YankHighlight { get; set; } = true;

    /// <summary>入力の先読み（キャレットの先に薄く出る提案）。Tab で受け入れ、Ctrl+→ で 1 語ずつ。</summary>
    public bool InlineSuggest { get; set; } = true;

    // Folding
    public string FoldMethod { get; set; } = "manual"; // manual, indent, marker, syntax

    // Behaviour
    public bool Hidden { get; set; } = true; // Allow hidden buffers
    public int History { get; set; } = 1000;

    // Mapping timeout — how long to wait for the next key of a multi-key
    // mapping (e.g. `jj`) before flushing the pending prefix as literal input.
    public bool Timeout { get; set; } = true;        // 'timeout' — on by default in Vim
    public int TimeoutLen { get; set; } = 1000;      // 'timeoutlen' — milliseconds
    public bool Ruler { get; set; } = true;
    public string BackSpace { get; set; } = "indent,eol,start";
    public string Clipboard { get; set; } = ""; // "unnamed" or "unnamedplus"
    public bool Modeline { get; set; } = false;

    // Apply a setting string like "number", "nonu", "tabstop=4"
    public string? Apply(string setting)
    {
        setting = setting.Trim();

        // `set option&` resets to default — treat as no-op (already at default on fresh instance)
        if (setting.EndsWith('&'))
            return null;

        if (TrySplitAssignment(setting, out var key, out var val))
            return ApplyKeyValue(key, val);

        // Boolean toggle/set/unset
        bool negate = setting.StartsWith("no", StringComparison.OrdinalIgnoreCase) && setting.Length > 2;
        string name = negate ? setting[2..] : setting;
        return ApplyBool(name.ToLower(), !negate);
    }

    private static bool TrySplitAssignment(string setting, out string key, out string value)
    {
        key = "";
        value = "";

        var eqIdx = setting.IndexOf('=');
        if (eqIdx < 0)
            return false;

        key = setting[..eqIdx].TrimEnd('+', '^', '-').ToLowerInvariant();
        value = setting[(eqIdx + 1)..];
        return key.Length > 0;
    }

    private string? ApplyBool(string name, bool value)
    {
        return name switch
        {
            "number" or "nu"                   => Set(() => Number = value),
            "relativenumber" or "rnu"          => Set(() => RelativeNumber = value),
            "cursorline" or "cul"              => Set(() => CursorLine = value),
            "wrap"                             => Set(() => Wrap = value),
            "expandtab" or "et"                => Set(() => ExpandTab = value),
            "autoindent" or "ai"               => Set(() => AutoIndent = value),
            "smartindent" or "si"              => Set(() => SmartIndent = value),
            "pairs"                            => Set(() => Pairs = value),
            "ignorecase" or "ic"               => Set(() => IgnoreCase = value),
            "smartcase" or "scs"               => Set(() => SmartCase = value),
            "hlsearch" or "hls"                => Set(() => HlSearch = value),
            "incsearch" or "is"                => Set(() => IncrSearch = value),
            "inccommand" or "icm"              => Set(() => IncCommand = value),
            "wrapscan" or "ws"                 => Set(() => WrapScan = value),
            "syntax"                           => Set(() => Syntax = value),
            "hidden"                           => Set(() => Hidden = value),
            "ruler"                            => Set(() => Ruler = value),
            "showmode"                         => Set(() => ShowMode = value),
            "showcmd"                          => Set(() => ShowCmd = value),
            // No-op options — parse silently, no effect in this editor
            "errorbells" or "eb"               => null,
            "visualbell" or "vb"               => null,
            "infercase" or "inf"               => null,
            "splitbelow" or "sb"               => null,
            "splitright" or "spr"              => null,
            "autoread" or "ar"                 => null,
            "autochdir" or "acd"               => null,
            "backup" or "bk"                   => null,
            "swapfile" or "swf"                => null,
            "wildmenu" or "wmnu"               => null,
            "showmatch" or "sm"                => null,
            "breakindent" or "bri"             => null,
            "undofile" or "udf"                => null,
            "lazyredraw" or "lz"               => null,
            "list"                             => Set(() => List = value),
            "spell"                            => Set(() => Spell = value),
            "highlightwhitespace" or "hlws"    => Set(() => HighlightWhitespace = value),
            "paste"                            => Set(() => Paste = value),
            "scrollbar"                        => Set(() => Scrollbar = value),
            "indentguides" or "ig"             => Set(() => IndentGuides = value),
            "bracketguides" or "bg"            => Set(() => BracketGuides = value),
            "linkedediting" or "lke"           => Set(() => LinkedEditing = value),
            "colorpreview" or "cpv"            => Set(() => ColorPreview = value),
            "minimap" or "mm"                  => Set(() => Minimap = value),
            "foldcolumn" or "fdc"              => Set(() => FoldColumn = value),
            "inlayhints" or "ih"               => Set(() => InlayHints = value),
            "semantictokens" or "st"           => Set(() => SemanticTokens = value),
            "breadcrumb" or "bc"               => Set(() => Breadcrumb = value),
            "inlinesuggest" or "isg"           => Set(() => InlineSuggest = value),
            "stickylines"                      => Set(() => StickyLines = value),
            "yankhighlight" or "yh"            => Set(() => YankHighlight = value),
            "rainbowbrackets" or "rb"          => Set(() => RainbowBrackets = value),
            "scrollanimation"                  => Set(() => ScrollAnimation = value),
            "compatible" or "cp"               => null,
            "modeline" or "ml"                 => Set(() => Modeline = value),
            "timeout" or "to"                  => Set(() => Timeout = value),
            "startofline" or "sol"             => null,
            "ttyfast" or "tf"                  => null,
            _                                  => null  // silently ignore unknown bool options
        };
    }

    private string? ApplyKeyValue(string key, string value)
    {
        return key switch
        {
            "tabstop" or "ts"               when int.TryParse(value, out var n) => Set(() => TabStop = n),
            "shiftwidth" or "sw"            when int.TryParse(value, out var n) => Set(() => ShiftWidth = n),
            "scrolloff" or "so"             when int.TryParse(value, out var n) => Set(() => ScrollOff = n),
            "history"                       when int.TryParse(value, out var n) => Set(() => History = n),
            "colorscheme" or "cs"                                               => Set(() => ColorScheme = value),
            "fontfamily"                                                         => Set(() => FontFamily = value),
            "fontsize"                      when double.TryParse(value, out var d) => Set(() => FontSize = d),
            "clipboard" or "cb"                                                 => Set(() => Clipboard = value),
            "backspace" or "bs"                                                 => Set(() => BackSpace = value),
            "fileencoding" or "fenc"        => Set(() => FileEncoding = value.ToLowerInvariant()),
            // No-op key=value options
            "mouse"                         => null,
            "encoding" or "enc"             => null,
            "iminsert"                      => null,
            "imsearch"                      => null,
            "laststatus" or "ls"            => null,
            "shortmess" or "shm"            => null,
            "wildignore" or "wig"           => null,
            "backupdir" or "bdir"           => null,
            "directory" or "dir"            => null,
            "undodir"                       => null,
            "softtabstop" or "sts"          => null,
            "textwidth" or "tw"             when int.TryParse(value, out var n) => Set(() => TextWidth = n),
            "pastetoggle" or "pt"           => Set(() => PasteToggle = value),
            "colorcolumn" or "cc"           when int.TryParse(value, out var n) => Set(() => ColorColumn = n),
            "colorcolumn" or "cc"           => null, // non-integer values (e.g. comma list) silently ignored
            "foldmethod" or "fdm"           => Set(() => FoldMethod = value.ToLowerInvariant()),
            "foldcolumn" or "fdc"           when int.TryParse(value, out var n) => Set(() => FoldColumn = n > 0),
            "completeopt" or "cot"          => null,
            "updatetime" or "ut"            => null,
            "timeoutlen" or "tm"            when int.TryParse(value, out var n) => Set(() => TimeoutLen = n),
            "timeoutlen" or "tm"            => null,
            "ttimeoutlen"                   => null,
            "listchars" or "lcs"            => Set(() => ListChars = value),
            "fileformat" or "ff"            when value is "unix" or "dos" or "mac" => Set(() => FileFormat = value),
            "fileformat" or "ff"            => null, // invalid value silently ignored
            "formatoptions" or "fo"         => null,
            "t_vb"                          => null,
            "t_si" or "t_ei" or "t_sr"      => null,
            _                               => null  // silently ignore unknown key=value options
        };
    }

    private static string? Set(Action action) { action(); return null; }
}
