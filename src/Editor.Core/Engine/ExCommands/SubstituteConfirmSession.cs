using System.Text.RegularExpressions;
using Editor.Core.Buffer;
using Editor.Core.Models;

namespace Editor.Core.Engine.ExCommands;

/// <summary>
/// :s///c の「置き換えますか (y/n/a/q/l)」を一致ごとに進める。エンジンは <see cref="Current"/> にカーソルを
/// 置いて問い、答えに応じて <see cref="ReplaceCurrent"/> / <see cref="MoveNext"/> を呼ぶ。
/// </summary>
internal sealed class SubstituteConfirmSession
{
    private readonly TextBuffer _buffer;
    private readonly Regex _regex;
    private readonly VimReplacement _replacement;
    private readonly bool _global;
    private int _endLine;
    private int _line;
    private int _column;   // 次に探し始める桁
    private Match? _match;

    internal SubstituteConfirmSession(TextBuffer buffer, Regex regex, VimReplacement replacement, bool global,
        int startLine, int endLine, string pattern)
    {
        _buffer = buffer;
        _regex = regex;
        _replacement = replacement;
        _global = global;
        _line = startLine;
        _endLine = endLine;
        Pattern = pattern;
    }

    public string Pattern { get; }
    public TextBuffer Buffer => _buffer;
    public int Replaced { get; private set; }
    public int LastChangedLine { get; private set; } = -1;

    /// <summary>今問うている一致（行・桁・長さ）。</summary>
    public (int Line, int Column, int Length) Current =>
        _match == null ? (_line, 0, 0) : (_line, _match.Index, _match.Length);

    public string ReplacementPreview => _match == null ? "" : _replacement.Expand(_match);

    /// <summary>次の一致へ。無ければ false。</summary>
    public bool MoveNext()
    {
        while (_line <= _endLine && _line < _buffer.LineCount)
        {
            var text = _buffer.GetLine(_line);
            if (_column <= text.Length)
            {
                var m = _regex.Match(text, _column);
                if (m.Success)
                {
                    _match = m;
                    return true;
                }
            }
            _line++;
            _column = 0;
        }
        _match = null;
        return false;
    }

    /// <summary>今の一致を置き換えて、次を探す位置を決める（g なしなら次の行へ）。</summary>
    public void ReplaceCurrent()
    {
        if (_match == null) return;
        var text = _buffer.GetLine(_line);
        var replaced = _replacement.Expand(_match);
        var newText = text[.._match.Index] + replaced + text[(_match.Index + _match.Length)..];
        int added = SubstituteCommands.ReplaceLineWithBreaks(_buffer, _line, newText);
        Replaced++;
        _endLine += added;
        int afterReplacement = _match.Index + replaced.Length;
        if (added > 0)
        {
            _line += added;
            afterReplacement = replaced.Length - replaced.LastIndexOf('\n') - 1;
        }
        LastChangedLine = _line;
        Skip(afterReplacement, _match.Length == 0);
    }

    /// <summary>今の一致を飛ばす。</summary>
    public void SkipCurrent()
    {
        if (_match == null) return;
        Skip(_match.Index + _match.Length, _match.Length == 0);
    }

    private void Skip(int column, bool emptyMatch)
    {
        if (!_global)
        {
            _line++;
            _column = 0;
        }
        else
        {
            _column = emptyMatch ? column + 1 : column;
        }
        _match = null;
    }

    public CursorPosition CursorPosition => _match == null
        ? new CursorPosition(Math.Clamp(_line, 0, Math.Max(0, _buffer.LineCount - 1)), 0)
        : new CursorPosition(_line, _match.Index);
}
