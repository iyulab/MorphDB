using System.Text;
using System.Text.RegularExpressions;
using MorphDB.Npgsql.Ddl;

namespace MorphDB.Npgsql.Infrastructure;

/// <summary>
/// Rewrites the column references in a caller-authored SQL fragment — a view's join condition or
/// computed column, a row-level security predicate — from logical names to the physical names the
/// table actually has, leaving everything else (operators, literals, keywords, function names)
/// untouched.
/// <para>
/// One rule for every fragment that names columns: a policy and a view expression are written the
/// same way by the same caller, so they must be read the same way. A single-quoted string literal is
/// copied verbatim — <c>'status'</c> is a value, never a column. A double-quoted identifier is a
/// column reference whose text is the name, so <c>"status"</c> and <c>status</c> resolve alike. A
/// bare or dotted identifier (<c>status</c>, <c>orders.status</c>) is offered to the caller's map.
/// A <c>{{placeholder}}</c> is copied verbatim too: <c>{{email}}</c> stands for the caller's value,
/// whatever the table's columns are called.
/// </para>
/// </summary>
internal static partial class SqlIdentifierRewriter
{
    /// <summary>
    /// Rewrites <paramref name="text"/>, replacing each identifier for which
    /// <paramref name="map"/> returns a value. An identifier the map returns <c>null</c> for is kept
    /// as written — it may be a keyword or a function name rather than a column.
    /// </summary>
    public static string Rewrite(string text, Func<string, string?> map)
    {
        var result = new StringBuilder(text.Length);
        var lastIndex = 0;

        foreach (Match match in Token().Matches(text))
        {
            result.Append(text, lastIndex, match.Index - lastIndex);
            result.Append(Translate(match.Value, map));
            lastIndex = match.Index + match.Length;
        }

        result.Append(text, lastIndex, text.Length - lastIndex);
        return result.ToString();
    }

    /// <summary>
    /// The identifiers <paramref name="text"/> names, in order — bare and dotted as written, a
    /// double-quoted one by its unquoted text. String literals and placeholders are not identifiers.
    /// </summary>
    public static IEnumerable<string> Identifiers(string text)
    {
        foreach (Match match in Token().Matches(text))
        {
            if (IsVerbatim(match.Value))
            {
                continue;
            }

            yield return NameOf(match.Value);
        }
    }

    /// <summary>The name as a fragment writes it: bare when it can stand so, otherwise double-quoted.</summary>
    public static string Written(string name) => BareIdentifier().IsMatch(name) && !InlineExpressionValidator.NeedsQuotes(name) ? name : DdlBuilder.QuoteIdentifier(name);

    private static string Translate(string token, Func<string, string?> map)
    {
        if (IsVerbatim(token))
        {
            return token;
        }

        return map(NameOf(token)) ?? token;
    }

    /// <summary>
    /// The name a token stands for: each part unquoted, joined by a dot, so <c>"orders"."status"</c>,
    /// <c>orders."status"</c> and <c>orders.status</c> are one reference.
    /// </summary>
    private static string NameOf(string token) =>
        string.Join('.', Part().Matches(token).Select(m => m.Value.StartsWith('"') ? Unquote(m.Value) : m.Value));

    private static bool IsVerbatim(string token) => token.StartsWith('\'') || token.StartsWith('{');

    private static string Unquote(string quoted) => quoted[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal);

    // A single-quoted literal, a placeholder, or an identifier: a bare or double-quoted name (quotes
    // escaped by doubling), optionally qualified by a table name written either way (<c>t.c</c>,
    // <c>t."c"</c>, <c>"t".c</c>, <c>"t"."c"</c>).
    [GeneratedRegex(@"'(?:[^']|'')*'|\{\{\w+(?:\.\w+)?\}\}|(?:\b[A-Za-z_][A-Za-z0-9_]*|""(?:[^""]|"""")*"")(?:\.(?:[A-Za-z_][A-Za-z0-9_]*\b|""(?:[^""]|"""")*""))?")]
    private static partial Regex Token();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex BareIdentifier();

    // One name inside an identifier token.
    [GeneratedRegex(@"""(?:[^""]|"""")*""|[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex Part();
}
