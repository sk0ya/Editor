using Editor.Core.Models;

namespace Editor.Core.Engine.Commands;

/// <summary>
/// Handles the LSP-trigger Normal mode commands (gd/gI/gY/gD/gr/ga/gA/gch/gct) — each just
/// emits a request event for the host to act on; no engine state is touched.
/// </summary>
internal class LspTriggerCommands
{
    public bool TryHandle(string cmd, List<VimEvent> events)
    {
        switch (cmd)
        {
            case "gd":
                events.Add(new GoToDefinitionRequestedEvent());
                return true;
            case "gI":
                events.Add(new GoToImplementationRequestedEvent());
                return true;
            case "gY":
                events.Add(new GoToTypeDefinitionRequestedEvent());
                return true;
            case "gD":
                events.Add(new GoToDeclarationRequestedEvent());
                return true;
            case "gr":
                events.Add(new FindReferencesRequestedEvent());
                return true;
            case "ga":
                events.Add(new CodeActionRequestedEvent());
                return true;
            case "gA":
                events.Add(new FixAllRequestedEvent());
                return true;
            case "gch":
                events.Add(new CallHierarchyRequestedEvent());
                return true;
            case "gct":
                events.Add(new TypeHierarchyRequestedEvent());
                return true;
            default:
                return false;
        }
    }
}
