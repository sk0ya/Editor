namespace Editor.Core.Models;

public record struct CursorPosition(int Line, int Column)
{
    public static readonly CursorPosition Zero = new(0, 0);

    public override readonly string ToString() => $"Ln{Line + 1}, Col{Column + 1}";
}
