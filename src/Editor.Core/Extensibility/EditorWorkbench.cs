namespace Editor.Core.Extensibility;

/// <summary>One entry of the host's buffer list (:ls). <c>Number</c> is 1-based and stable while the buffer lives.</summary>
public sealed record WorkbenchBuffer(
    int Number,
    string Name,
    string? FilePath,
    bool IsModified,
    bool IsCurrent,
    bool IsAlternate,
    int Line);

/// <summary>
/// Lets a host that owns the documents (one control per tab, its own tab strip) answer the buffer
/// commands — :ls :b :bn :bp :bfirst :blast :bd :enew :wa :qa — instead of the engine's internal
/// <see cref="Buffer.BufferManager"/>. Calls arrive on the UI thread. Methods return an error message
/// (shown as "E: …") or null on success.
/// </summary>
public interface IEditorWorkbench
{
    IReadOnlyList<WorkbenchBuffer> Buffers { get; }

    /// <summary>:b N / :b name / :bn / :bp — bring buffer <paramref name="number"/> to the front.</summary>
    string? ActivateBuffer(int number);

    /// <summary>:enew — open a new empty buffer.</summary>
    string? NewBuffer();

    /// <summary>:bd [N] — close buffer N (null = the current one). Without force, refuse a modified buffer.</summary>
    string? CloseBuffer(int? number, bool force);

    /// <summary>:wa / :wqa / :xa — save every modified buffer that has a file. <paramref name="onlyModified"/> is always true today.</summary>
    string? SaveAll(bool onlyModified);

    /// <summary>:qa / :wqa / :xa — close every buffer. Without force, refuse when one is modified.
    /// <paramref name="afterWrite"/>: wait for the saves started by <see cref="SaveAll"/> first.</summary>
    string? CloseAll(bool force, bool afterWrite);

    /// <summary>
    /// :bufdo / :argdo / :windo / :tabdo — bring each file (<paramref name="paths"/>; null = every buffer) to the
    /// front in turn and run the Ex <paramref name="command"/> there. May finish asynchronously; return null
    /// once it has started, or an error.
    /// </summary>
    string? RunInBuffers(IReadOnlyList<string>? paths, string command);
}
