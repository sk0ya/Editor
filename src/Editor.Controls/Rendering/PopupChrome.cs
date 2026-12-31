using System.Windows.Data;
using System.Windows.Controls;
using System.Windows;
using Editor.Core.Lsp;
using Editor.Controls.Themes;
using System.Windows.Media;

namespace Editor.Controls.Rendering;

/// <summary>
/// Shared chrome (background/border brushes) for the floating popups drawn over the text area —
/// IME candidates (in <see cref="EditorCanvas"/>), signature help / completion / code actions (in
/// <see cref="LspOverlayRenderer"/>). Theme-independent, so defined once and frozen.
/// </summary>
internal static class PopupChrome
{
    public static readonly SolidColorBrush Bg1    = Freeze(new SolidColorBrush(Color.FromArgb(0xF0, 0x25, 0x26, 0x33)));
    public static readonly SolidColorBrush Bg2    = Freeze(new SolidColorBrush(Color.FromArgb(0xF0, 0x1E, 0x1F, 0x29)));
    public static readonly SolidColorBrush Bg3    = Freeze(new SolidColorBrush(Color.FromArgb(0xEE, 0x1E, 0x1F, 0x29)));
    public static readonly SolidColorBrush DocBg  = Freeze(new SolidColorBrush(Color.FromArgb(0xF0, 0x26, 0x27, 0x35)));
    public static readonly Pen             Border = FreezePen(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(0x63, 0x65, 0x72))), 1));

    public static Brush DiagnosticBrush(EditorTheme theme, DiagnosticSeverity severity) => severity switch
    {
        DiagnosticSeverity.Error => theme.DiagnosticError,
        DiagnosticSeverity.Warning => theme.DiagnosticWarning,
        DiagnosticSeverity.Information => theme.DiagnosticInfo,
        _ => theme.DiagnosticHint,
    };

    /// <summary>角丸・枠なしのボタンの形。背景と余白はボタン自身の値に従う。</summary>
    public static ControlTemplate FlatButtonTemplate()
    {
        static Binding FromButton(string property) => new(property) { RelativeSource = RelativeSource.TemplatedParent };

        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(System.Windows.Controls.Border.BackgroundProperty, FromButton(nameof(Button.Background)));
        border.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(5));
        border.SetValue(System.Windows.Controls.Border.PaddingProperty, FromButton(nameof(Button.Padding)));
        border.AppendChild(content);
        return new ControlTemplate(typeof(Button)) { VisualTree = border };
    }

    private static SolidColorBrush Freeze(SolidColorBrush b) { b.Freeze(); return b; }
    private static Pen FreezePen(Pen p) { p.Freeze(); return p; }
}
