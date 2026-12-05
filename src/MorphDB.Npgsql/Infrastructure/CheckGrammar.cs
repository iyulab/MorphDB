using System.Text.RegularExpressions;
using MorphDB.Core.Models;
using MorphDB.Npgsql.Pipeline.Validators;

namespace MorphDB.Npgsql.Infrastructure;

/// <summary>
/// The single definition of the CHECK expression grammar (§3.10-C1: the app-layer parser is the
/// canon; CHECK is a virtual constraint, never emitted into DDL). A declaration is accepted only
/// when the evaluator can actually enforce it — accepting more grammar than the evaluator speaks
/// would let a declared constraint silently not constrain. Grammar: comparisons
/// (<c>field op value</c>, <c>field op field</c> with <c>&gt; &gt;= &lt; &lt;= = == != &lt;&gt;</c>),
/// <c>field MATCHES 'regex'</c>, combined with <c>AND</c>/<c>OR</c> and parentheses.
/// </summary>
public static partial class CheckGrammar
{
    public const string SupportedForms =
        "Supported CHECK forms: <field> <op> <value>, <field> <op> <field> " +
        "(op: > >= < <= = == != <>), <field> MATCHES '<regex>', " +
        "combined with AND / OR and parentheses.";

    /// <summary>
    /// Rejects an expression the evaluator cannot enforce. Declaration-time gate: a CHECK outside
    /// the grammar would be stored, never evaluated (the evaluator skips what it cannot parse),
    /// and the caller would trust a constraint that constrains nothing.
    /// </summary>
    public static void EnsureSupported(string expression)
    {
        if (!IsSupported(expression))
        {
            throw new ArgumentException(
                $"CHECK expression '{expression}' is not enforceable. {SupportedForms}");
        }
    }

    /// <summary>
    /// Rejects an expression that reads a field the table does not have. The grammar alone cannot tell a
    /// typo from a field: the evaluator skips a comparison whose field has no value, so a misspelt name
    /// would be stored and never constrain anything. Names that start with an underscore are system
    /// columns, which a record's payload does not carry; they are left alone.
    /// </summary>
    public static void EnsureFieldsExist(string expression, IEnumerable<string> columnNames)
    {
        var known = new HashSet<string>(columnNames, StringComparer.OrdinalIgnoreCase);
        var unknown = Fields(expression).Where(f => !f.StartsWith('_') && !known.Contains(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (unknown.Count > 0)
        {
            throw new ArgumentException(
                $"CHECK expression '{expression}' names {(unknown.Count == 1 ? "a field" : "fields")} the table does not have: "
                + string.Join(", ", unknown.Select(f => $"'{f}'")) + ".");
        }
    }

    /// <summary>
    /// The declaration gate a CHECK passes wherever it is declared — on a new table, a new column, or a column changed:
    /// the grammar (<see cref="EnsureSupported"/>), the fields (<see cref="EnsureFieldsExist"/>) and their types
    /// (<see cref="EnsureTypesFit"/>), read against the columns the table will have.
    /// </summary>
    public static void EnsureDeclarable(string expression, IEnumerable<(string Name, MorphDataType Type)> columns)
    {
        var list = columns.ToList();
        EnsureSupported(expression);
        EnsureFieldsExist(expression, list.Select(c => c.Name));
        EnsureTypesFit(expression, list);
    }

    /// <summary>
    /// Rejects an expression with a part that lets values through unchecked: a literal the column's type
    /// cannot read (<c>done = 1</c> on a boolean, <c>qty &gt; 'abc'</c> on a number, an unquoted number on text), a
    /// comparison with <c>null</c>, two columns whose types are not compared as values (a date with an integer), a
    /// pattern on a column that is not text, or a pattern that is not a regular expression. The evaluator passes a value each of
    /// these cannot read, so a declaration that holds one would be stored and constrain less than it says. A field the columns do not
    /// name (a system column) is left to <see cref="EnsureFieldsExist"/>.
    /// </summary>
    public static void EnsureTypesFit(string expression, IEnumerable<(string Name, MorphDataType Type)> columns)
    {
        var types = new Dictionary<string, MorphDataType>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, type) in columns)
            types[name] = type;

        var problems = TypeProblems(expression, types).Distinct().ToList();
        if (problems.Count > 0)
        {
            throw new ArgumentException(
                $"CHECK expression '{expression}' lets values through unchecked: " + string.Join("; ", problems) + ".");
        }
    }

    private static IEnumerable<string> TypeProblems(string expression, IReadOnlyDictionary<string, MorphDataType> types)
    {
        expression = expression.Trim();
        while (expression.StartsWith('(') && expression.EndsWith(')') && IsBalanced(expression[1..^1]))
        {
            expression = expression[1..^1].Trim();
        }

        foreach (var op in (string[])["OR", "AND"])
        {
            var parts = SplitByLogicalOperator(expression, op);
            if (parts.Count > 1)
                return parts.SelectMany(p => TypeProblems(p, types));
        }

        if (SimplePattern().Match(expression) is { Success: true } simple)
        {
            var field = simple.Groups["field"].Value;
            var value = simple.Groups["value"].Value;
            if (value.Equals("null", StringComparison.OrdinalIgnoreCase))
                return [$"a comparison with null says nothing about '{field}' (declare the column not nullable instead)"];
            return types.TryGetValue(field, out var type) && !CheckOperand.Reads(type, value)
                ? [$"'{field}' is {Name(type)} and {value} is not a value of that type" + (CheckOperand.IsText(type) ? " (quote it)" : "")]
                : [];
        }

        if (CrossFieldPattern().Match(expression) is { Success: true } cross)
        {
            var (left, right) = (cross.Groups["field1"].Value, cross.Groups["field2"].Value);
            return types.TryGetValue(left, out var l) && types.TryGetValue(right, out var r) && !CheckOperand.Compares(l, r)
                ? [$"'{left}' is {Name(l)} and '{right}' is {Name(r)}, which are not compared as values"]
                : [];
        }

        if (MatchesPattern().Match(expression) is { Success: true } matches)
        {
            var field = matches.Groups["field"].Value;
            var problems = new List<string>();
            if (types.TryGetValue(field, out var type) && !CheckOperand.IsText(type))
                problems.Add($"'{field}' is {Name(type)} and MATCHES reads text");
            try
            {
                _ = new Regex(matches.Groups["pattern"].Value);
            }
            catch (ArgumentException)
            {
                problems.Add($"'{matches.Groups["pattern"].Value}' is not a regular expression");
            }

            return problems;
        }

        return [];
    }

    private static string Name(MorphDataType type) => type.ToString().ToLowerInvariant();

    /// <summary>The field names a supported expression reads, in order of appearance.</summary>
    public static IReadOnlyList<string> Fields(string expression) =>
        [.. FieldSpans(expression, 0).Select(span => expression.Substring(span.Start, span.Length))];

    /// <summary>
    /// <paramref name="expression"/> with every field it reads as <paramref name="from"/> — in any case, as a field is looked
    /// up — read as <paramref name="to"/> instead. Only the fields change: a quoted literal or a pattern that reads the same is
    /// a value and is left as it is, and so is every other character. False when <paramref name="to"/> cannot be written as a
    /// field: a name with a character a field does not take, or one the grammar would read as something else (<c>null</c>, a
    /// number, a keyword) — the expression would then read other fields than it did, or none.
    /// </summary>
    public static bool TryRenameField(string expression, string from, string to, out string renamed)
    {
        renamed = expression;
        var spans = FieldSpans(expression, 0)
            .Where(span => expression.AsSpan(span.Start, span.Length).Equals(from, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (spans.Count == 0)
            return true;

        var builder = new System.Text.StringBuilder(expression);
        foreach (var (start, length) in spans.OrderByDescending(span => span.Start))
            builder.Remove(start, length).Insert(start, to);
        renamed = builder.ToString();

        var expected = Fields(expression).Select(f => f.Equals(from, StringComparison.OrdinalIgnoreCase) ? to : f);
        return IsSupported(renamed) == IsSupported(expression) && Fields(renamed).SequenceEqual(expected, StringComparer.Ordinal);
    }

    /// <summary>
    /// Where each field a supported expression reads stands in it, in order of appearance: the descent
    /// <see cref="IsSupported"/> makes, keeping the place in <paramref name="expression"/> of each part it reads.
    /// </summary>
    /// <param name="expression">The expression, or one part of it.</param>
    /// <param name="offset">Where <paramref name="expression"/> starts in the whole one.</param>
    private static IEnumerable<(int Start, int Length)> FieldSpans(string expression, int offset)
    {
        (expression, offset) = Trimmed(expression, offset);
        while (expression.StartsWith('(') && expression.EndsWith(')') && IsBalanced(expression[1..^1]))
        {
            (expression, offset) = Trimmed(expression[1..^1], offset + 1);
        }

        foreach (var op in (string[])["OR", "AND"])
        {
            var parts = SplitSpans(expression, op);
            if (parts.Count > 1)
                return parts.SelectMany(p => FieldSpans(expression.Substring(p.Start, p.Length), offset + p.Start));
        }

        Group[] fields = SimplePattern().Match(expression) is { Success: true } simple ? [simple.Groups["field"]]
            : CrossFieldPattern().Match(expression) is { Success: true } cross ? [cross.Groups["field1"], cross.Groups["field2"]]
            : MatchesPattern().Match(expression) is { Success: true } matches ? [matches.Groups["field"]]
            : [];
        return fields.Select(field => (offset + field.Index, field.Length));
    }

    private static (string Text, int Offset) Trimmed(string text, int offset)
    {
        var start = text.TrimStart();
        return (start.TrimEnd(), offset + text.Length - start.Length);
    }

    public static bool IsSupported(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return false;
        }

        expression = expression.Trim();
        while (expression.StartsWith('(') && expression.EndsWith(')') && IsBalanced(expression[1..^1]))
        {
            expression = expression[1..^1].Trim();
        }

        var orParts = SplitByLogicalOperator(expression, "OR");
        if (orParts.Count > 1)
        {
            return orParts.All(IsSupported);
        }

        var andParts = SplitByLogicalOperator(expression, "AND");
        if (andParts.Count > 1)
        {
            return andParts.All(IsSupported);
        }

        return SimplePattern().IsMatch(expression)
            || CrossFieldPattern().IsMatch(expression)
            || MatchesPattern().IsMatch(expression);
    }

    /// <summary>Splits by a logical operator at depth zero, respecting parentheses.</summary>
    public static List<string> SplitByLogicalOperator(string expression, string op) =>
        [.. SplitSpans(expression, op).Select(span => expression.Substring(span.Start, span.Length).Trim())];

    /// <summary>The parts <see cref="SplitByLogicalOperator"/> splits into, as where each stands in <paramref name="expression"/>, untrimmed.</summary>
    private static List<(int Start, int Length)> SplitSpans(string expression, string op)
    {
        var result = new List<(int Start, int Length)>();
        var depth = 0;
        var lastSplit = 0;
        var opPattern = $" {op} ";
        var i = 0;

        while (i < expression.Length)
        {
            if (expression[i] == '(')
            {
                depth++;
            }
            else if (expression[i] == ')')
            {
                depth--;
            }
            else if (depth == 0
                && i + opPattern.Length <= expression.Length
                && expression.Substring(i, opPattern.Length).Equals(opPattern, StringComparison.OrdinalIgnoreCase))
            {
                result.Add((lastSplit, i - lastSplit));
                i += opPattern.Length;
                lastSplit = i;
                continue;
            }

            i++;
        }

        result.Add((lastSplit, expression.Length - lastSplit));
        return result;
    }

    public static bool IsBalanced(string expression)
    {
        var depth = 0;
        foreach (var c in expression)
        {
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
            }

            if (depth < 0)
            {
                return false;
            }
        }

        return depth == 0;
    }

    [GeneratedRegex(@"^(?<field>\w+)\s*(?<op>>=|<=|==|!=|<>|[><=])\s*(?<value>'[^']*'|-?\d+(\.\d+)?|true|false|null)$", RegexOptions.IgnoreCase)]
    public static partial Regex SimplePattern();

    [GeneratedRegex(@"^(?<field1>\w+)\s*(?<op>>=|<=|==|!=|<>|[><=])\s*(?<field2>\w+)$")]
    public static partial Regex CrossFieldPattern();

    [GeneratedRegex(@"^(?<field>\w+)\s+MATCHES\s+'(?<pattern>[^']+)'$", RegexOptions.IgnoreCase)]
    public static partial Regex MatchesPattern();
}
