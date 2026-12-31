using Editor.Core.Models;
using Editor.Core.Navigation;

namespace Editor.Core.Engine.ExCommands;

/// <summary>
/// 画面内ジャンプの Ex コマンド：<c>:JumpWord</c>・<c>:JumpSelect</c>・<c>:JumpLine</c>（札を出すのはホスト）。
/// VsVim と共用の .vimrc の <c>:vsc ツール.InvokePeasyMotion</c> などもここで受ける——PeasyMotion の 3 つだけで、
/// ほかの <c>:vsc</c> は知らないコマンドのまま（E492）。
/// </summary>
internal static class JumpCommands
{
    public static bool TryHandle(string cmd, out ExResult result)
    {
        JumpLabelKind? kind = cmd switch
        {
            "JumpWord" => JumpLabelKind.Word,
            "JumpSelect" => JumpLabelKind.WordSelect,
            "JumpLine" => JumpLabelKind.LineWord,
            _ => null,
        };
        if (kind is null)
        {
            var space = cmd.IndexOf(' ');
            if (space > 0 && cmd[..space] is "vsc" or "vscmd")
                kind = JumpLabels.FromPeasyMotionCommand(cmd[(space + 1)..]);
        }
        if (kind is { } k)
        {
            result = new ExResult(true, null, new JumpLabelsRequestedEvent(k));
            return true;
        }
        result = null!;
        return false;
    }
}
