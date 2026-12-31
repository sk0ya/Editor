using Editor.Core.Config;

namespace Editor.Core.Engine;

/// <summary>
/// Vim スクリプトの行の読み取りと条件の評価。.vimrc を読む <see cref="VimConfig"/> と、打ち込まれたコマンドを実行する
/// <see cref="ExCommands.ScriptingCommands"/> の両方が使う（走らせ方——誤りで止めるか読み飛ばすか——はそれぞれが持つ）。
/// </summary>
internal static class VimScript
{
    public const int MaxFunctionCallDepth = 20;
    public const int MaxForListItems = 1000;
    public const int MaxForIterations = 10000;

    public static bool TryParseIfCommand(string line, out string expression)
    {
        expression = "";
        if (line.Length < 2 ||
            !line[..2].Equals("if", StringComparison.OrdinalIgnoreCase) ||
            (line.Length > 2 && !char.IsWhiteSpace(line[2])))
            return false;

        expression = line.Length > 2 ? line[2..].Trim() : "";
        return true;
    }

    public static bool TryParseForCommand(string line, out string variableName, out string listExpression)
    {
        variableName = "";
        listExpression = "";

        if (line.Length < 3 ||
            !line[..3].Equals("for", StringComparison.OrdinalIgnoreCase) ||
            (line.Length > 3 && !char.IsWhiteSpace(line[3])))
            return false;

        var rest = line.Length > 3 ? line[3..].TrimStart() : "";
        var variableEnd = 0;
        while (variableEnd < rest.Length && !char.IsWhiteSpace(rest[variableEnd]))
            variableEnd++;

        if (variableEnd == 0)
            return false;

        var inStart = variableEnd;
        while (inStart < rest.Length && char.IsWhiteSpace(rest[inStart]))
            inStart++;

        if (inStart + 2 > rest.Length ||
            !rest.AsSpan(inStart, 2).Equals("in", StringComparison.OrdinalIgnoreCase))
            return false;

        var expressionStart = inStart + 2;
        if (expressionStart < rest.Length && !char.IsWhiteSpace(rest[expressionStart]))
            return false;

        while (expressionStart < rest.Length && char.IsWhiteSpace(rest[expressionStart]))
            expressionStart++;

        if (expressionStart >= rest.Length)
            return false;

        variableName = rest[..variableEnd].Trim();
        listExpression = rest[expressionStart..].Trim();
        return true;
    }

    public static bool TryParseFunctionCommand(string line, out string name, out IReadOnlyList<string> parameters)
    {
        name = "";
        parameters = [];

        if (!line.StartsWith("function", StringComparison.OrdinalIgnoreCase))
            return false;

        var restStart = "function".Length;
        if (line.Length > restStart && line[restStart] == '!')
            restStart++;
        else if (line.Length > restStart && !char.IsWhiteSpace(line[restStart]))
            return false;

        var rest = line.Length > restStart ? line[restStart..].Trim() : "";
        return TryParseNameAndList(rest, out name, out parameters);
    }

    /// <summary><c>name(a, b)</c> を名前と中身へ分ける。空の項目があれば false。</summary>
    private static bool TryParseNameAndList(string text, out string name, out IReadOnlyList<string> items)
    {
        name = "";
        items = [];
        var openParen = text.IndexOf('(');
        if (openParen <= 0 || !text.EndsWith(')'))
            return false;

        name = text[..openParen].Trim();
        var content = text[(openParen + 1)..^1].Trim();
        if (content.Length == 0)
            return true;
        if (!TrySplitCommaSeparated(content, out var parts))
            return false;

        items = parts.Select(p => p.Trim()).ToArray();
        return items.All(item => item.Length > 0);
    }

    public static bool TryParseCallCommand(string cmd, out string name, out IReadOnlyList<string> arguments)
    {
        name = "";
        arguments = [];

        if (!cmd.StartsWith("call", StringComparison.OrdinalIgnoreCase) ||
            (cmd.Length > 4 && !char.IsWhiteSpace(cmd[4])))
            return false;

        var rest = cmd.Length > 4 ? cmd[4..].Trim() : "";
        return TryParseNameAndList(rest, out name, out arguments);
    }

    public static (int ElseIndex, int EndifIndex) FindIfBlock(IReadOnlyList<string> lines, int ifIndex, int end)
    {
        var depth = 0;
        var elseIndex = -1;

        for (var index = ifIndex + 1; index < end; index++)
        {
            var line = lines[index];
            if (line.Length == 0)
                continue;

            if (TryParseIfCommand(line, out _))
            {
                depth++;
                continue;
            }

            if (line.Equals("endif", StringComparison.OrdinalIgnoreCase))
            {
                if (depth == 0)
                    return (elseIndex, index);

                depth--;
                continue;
            }

            if (depth == 0 &&
                elseIndex < 0 &&
                line.Equals("else", StringComparison.OrdinalIgnoreCase))
            {
                elseIndex = index;
            }
        }

        return (elseIndex, -1);
    }

    public static int FindForBlockEnd(IReadOnlyList<string> lines, int forIndex, int end) =>
        FindBlockEnd(lines, forIndex, end, line => TryParseForCommand(line, out _, out _), "endfor");

    public static int FindFunctionBlockEnd(IReadOnlyList<string> lines, int functionIndex, int end) =>
        FindBlockEnd(lines, functionIndex, end, line => TryParseFunctionCommand(line, out _, out _), "endfunction");

    /// <summary>入れ子を数えて、対になる終わりの行を返す（無ければ -1）。</summary>
    private static int FindBlockEnd(IReadOnlyList<string> lines, int startIndex, int end, Func<string, bool> opens, string closer)
    {
        var depth = 0;
        for (var index = startIndex + 1; index < end; index++)
        {
            var line = lines[index];
            if (opens(line)) depth++;
            else if (line.Equals(closer, StringComparison.OrdinalIgnoreCase) && depth-- == 0) return index;
        }
        return -1;
    }

    public static bool TryParseListLiteral(string expression, out List<string> items)
    {
        items = [];
        expression = expression.Trim();
        if (expression.Length < 2 || expression[0] != '[' || expression[^1] != ']')
            return false;

        var content = expression[1..^1].Trim();
        if (content.Length == 0)
            return true;

        if (!TrySplitCommaSeparated(content, out var rawItems, rejectNestedListBrackets: true))
            return false;

        foreach (var rawItem in rawItems)
        {
            var item = rawItem.Trim();
            if (item.Length == 0)
                return false;

            if (item.Length >= 2 &&
                ((item[0] == '"' && item[^1] == '"') ||
                 (item[0] == '\'' && item[^1] == '\'')))
            {
                if (items.Count < MaxForListItems)
                    items.Add(StripQuotes(item));
                continue;
            }

            var evaluated = ExpressionEvaluator.Evaluate(item);
            if (evaluated == null)
                return false;

            if (items.Count < MaxForListItems)
                items.Add(evaluated);
        }

        return true;
    }

    public static bool TrySplitCommaSeparated(
        string content,
        out List<string> items,
        bool rejectNestedListBrackets = false)
    {
        items = [];
        var start = 0;
        char quote = '\0';
        var escaped = false;

        for (var index = 0; index < content.Length; index++)
        {
            var ch = content[index];
            if (SkipQuoted(content, ref index, ref quote, ref escaped)) continue;

            if (ch is '\'' or '"')
            {
                quote = ch;
                continue;
            }

            if (rejectNestedListBrackets && ch is '[' or ']')
                return false;

            if (ch == ',')
            {
                items.Add(content[start..index]);
                start = index + 1;
            }
        }

        if (quote != '\0' || escaped)
            return false;

        items.Add(content[start..]);
        return true;
    }

    /// <summary>"…" か '…' で囲まれた文字列か。</summary>
    public static bool IsStringLiteral(string expr) =>
        expr.Length >= 2 && expr[0] is '"' or '\'' && expr[^1] == expr[0];

    /// <summary>引用符の中なら1文字ぶん進めて true（"" は \ の次を、'' は '' を文字として飛ばす）。外なら何もせず false。</summary>
    public static bool SkipQuoted(string text, ref int index, ref char quote, ref bool escaped)
    {
        if (quote == '\0') return false;
        var ch = text[index];
        if (escaped) escaped = false;
        else if (quote == '"' && ch == '\\') escaped = true;
        else if (quote == '\'' && ch == '\'' && index + 1 < text.Length && text[index + 1] == '\'') index++;
        else if (ch == quote) quote = '\0';
        return true;
    }

    /// <summary><c>:let mapleader …</c> か。</summary>
    public static bool IsMapLeaderLetCommand(string cmd) =>
        cmd.StartsWith("let ", StringComparison.OrdinalIgnoreCase) &&
        cmd[3..].Split('=', 2)[0].Trim().Equals("mapleader", StringComparison.OrdinalIgnoreCase);

    public static bool IsValidVariableName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var bare = name.Length > 2 && name[1] == ':' ? name[2..] : name;
        if (bare.Length == 0 || !(char.IsLetter(bare[0]) || bare[0] == '_')) return false;
        return bare.All(ch => char.IsLetterOrDigit(ch) || ch == '_');
    }

    public static bool IsValidFunctionName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var bare = name.Length > 2 && name[1] == ':' ? name[2..] : name;
        if (bare.Length == 0 || !(char.IsLetter(bare[0]) || bare[0] == '_')) return false;
        return bare.All(ch => char.IsLetterOrDigit(ch) || ch is '_' or '#');
    }

    public static bool IsValidArgumentName(string name) =>
        name.Length > 0 &&
        (char.IsLetter(name[0]) || name[0] == '_') &&
        name.All(ch => char.IsLetterOrDigit(ch) || ch == '_');

    public static string StripQuotes(string s) =>
        s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\''))
            ? s[1..^1]
            : s;

    public static bool EvaluateCondition(string expr, IReadOnlyDictionary<string, string> variables)
    {
        expr = expr.Trim();
        if (expr.Length == 0)
            return false;

        if (expr[0] == '!')
            return !EvaluateCondition(expr[1..], variables);

        if (IsStringLiteral(expr))
            return IsTruthy(StripQuotes(expr));

        if (TryGetVariable(expr, variables, out var variableValue))
            return IsTruthy(variableValue);

        if (ExpressionEvaluator.Evaluate(expr) is { } arithmeticValue)
            return IsTruthy(arithmeticValue);

        if (int.TryParse(expr, out var n))
            return n != 0;

        return false;
    }

    public static bool TryGetVariable(string name, IReadOnlyDictionary<string, string> variables, out string value)
    {
        if (variables.TryGetValue(name, out value!))
            return true;

        if (!name.Contains(':') && variables.TryGetValue("g:" + name, out value!))
            return true;

        value = "";
        return false;
    }

    private static bool IsTruthy(string value)
    {
        value = value.Trim();
        if (value.Length == 0)
            return false;

        if (double.TryParse(value, out var number))
            return number != 0;

        if (bool.TryParse(value, out var boolean))
            return boolean;

        return false;
    }

    /// <summary>
    /// 関数を呼ぶ。引数を a:名前 に束ね、<paramref name="run"/> で本体を走らせ、終わったら元の値へ戻す。
    /// 呼べないときは Vim のエラー文を返す（呼べたら null）。
    /// </summary>
    public static string? Call(
        string name,
        IReadOnlyList<string> argumentExpressions,
        IReadOnlyDictionary<string, VimFunctionDefinition> functions,
        IDictionary<string, string> variables,
        Func<string, string> evaluate,
        ref int depth,
        Action<VimFunctionDefinition> run)
    {
        if (!functions.TryGetValue(name, out var function))
            return "E117: Unknown function: " + name;
        if (depth >= MaxFunctionCallDepth)
            return "E132: Function call depth is higher than 'maxfuncdepth'";
        if (argumentExpressions.Count < function.Parameters.Count)
            return "E119: Not enough arguments for function: " + name;
        if (argumentExpressions.Count > function.Parameters.Count)
            return "E118: Too many arguments for function: " + name;

        var bound = argumentExpressions.Select(evaluate)
            .Select((value, i) => (Name: "a:" + function.Parameters[i], Value: value))
            .Append((Name: "a:0", Value: argumentExpressions.Count.ToString()))
            .ToArray();
        // 同じ名前の引数が2つあっても、戻すのは呼ぶ前の値
        var previous = bound.DistinctBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
            .Select(b => (b.Name, Value: variables.TryGetValue(b.Name, out var old) ? old : null)).ToArray();
        foreach (var (key, value) in bound) variables[key] = value;

        depth++;
        try
        {
            run(function);
            return null;
        }
        finally
        {
            depth--;
            foreach (var (key, value) in previous)
            {
                if (value == null) variables.Remove(key);
                else variables[key] = value;
            }
        }
    }
}
