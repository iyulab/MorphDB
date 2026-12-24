using System.Collections.Frozen;
using MorphDB.Core.Exceptions;

namespace MorphDB.Npgsql.Infrastructure;

/// <summary>
/// The single gate for a caller-authored expression that reaches SQL verbatim: index predicates, row-level
/// security expressions, and a view's join conditions and computed columns.
/// <para>
/// The service runs what is written with its own database role, so an expression must stay two ways. It stays
/// <em>in its clause</em>: parentheses balance, there is no statement separator and no comment, and text is quoted only in the
/// forms this reads the way PostgreSQL does — <c>'…'</c> and <c>"…"</c>, a quote inside doubled. The other forms (<c>E'…'</c>,
/// <c>U&amp;'…'</c>, <c>$tag$…$tag$</c>) end by other rules, and reading one wrongly is taking code for text.
/// And it stays <em>in its row</em>: it computes over the columns of the tables it is declared on, so it holds no query, calls only
/// the functions in <see cref="Functions"/> — ones that compute from their arguments, not ones that read a table, a file or a
/// setting, or change anything — and does not look a name up in the database's catalog.
/// </para>
/// <para>
/// Anything this does not know is refused rather than passed through. Every place a caller's expression is spliced into SQL
/// should appear in the list above, and every entry in that list should call this.
/// </para>
/// </summary>
internal static class InlineExpressionValidator
{
    /// <summary>The functions an expression may call. Each computes from its arguments (and the clock); none reads or changes anything else.</summary>
    public static readonly FrozenSet<string> Functions = Set(
        // Conditional
        "coalesce nullif greatest least num_nulls num_nonnulls",
        // Text
        "ascii bit_length btrim casefold char_length character_length chr concat concat_ws format initcap left length lower lpad ltrim md5 normalize "
        + "octet_length overlay position regexp_count regexp_instr regexp_like regexp_match regexp_replace regexp_substr repeat replace reverse "
        + "right rpad rtrim split_part starts_with string_to_array strpos substr substring to_hex translate trim upper",
        // Numeric
        "abs acos asin atan atan2 cbrt ceil ceiling cos degrees div exp floor gcd lcm ln log log10 min_scale mod pi power radians round scale "
        + "sign sin sqrt tan trim_scale trunc width_bucket",
        // Date and time
        "age clock_timestamp current_time current_timestamp date date_add date_bin date_part date_subtract date_trunc extract isfinite justify_days "
        + "justify_hours justify_interval localtime localtimestamp make_date make_interval make_time make_timestamp make_timestamptz now "
        + "statement_timestamp timezone to_char to_date to_number to_timestamp transaction_timestamp",
        // JSON and arrays
        "json_array_length json_extract_path json_extract_path_text json_typeof jsonb_array_length jsonb_build_array jsonb_build_object "
        + "jsonb_extract_path jsonb_extract_path_text jsonb_path_exists jsonb_path_match jsonb_path_query_array jsonb_path_query_first jsonb_set "
        + "jsonb_strip_nulls jsonb_typeof array_append array_cat array_length array_lower array_ndims array_position array_positions "
        + "array_prepend array_remove array_replace array_to_string array_upper cardinality trim_array",
        // Text search and ranges
        "plainto_tsquery phraseto_tsquery to_tsquery to_tsvector ts_rank ts_rank_cd websearch_to_tsquery daterange int4range int8range isempty "
        + "numrange tsrange tstzrange",
        // Aggregates and window functions
        "array_agg avg bool_and bool_or count every json_agg jsonb_agg jsonb_object_agg max min mode percentile_cont percentile_disc stddev "
        + "stddev_pop stddev_samp string_agg sum var_pop var_samp variance cume_dist dense_rank first_value lag last_value lead nth_value ntile "
        + "percent_rank rank row_number");

    // What else a parenthesis may follow: the keywords an expression groups with, and the types that take a length or a precision.
    private static readonly FrozenSet<string> BeforeParenthesis = Set(
        "all and any between by case cast distinct else escape filter from group ilike in is like not or over overlaps row similar some symmetric then to using "
        + "when zone",
        "bit char character decimal float interval numeric time timestamp timestamptz timetz varchar varying");

    // Words that make a query of what is inside a parenthesis. The rest of a query's words need one of these, or a parenthesis
    // after a word that takes none.
    private static readonly FrozenSet<string> QueryWords = Set("select table");

    // Types whose value is an object of the database, found by name: a cast to one asks the catalog what is there.
    private static readonly FrozenSet<string> CatalogTypes = Set(
        "regclass regcollation regconfig regdatabase regdictionary regnamespace regoper regoperator regproc regprocedure regrole regtype");

    /// <summary>
    /// Refuses <paramref name="expression"/> if it could escape the clause it will be emitted into, or reach past the row it is
    /// computed over. <paramref name="clause"/> names the kind of expression, for the caller's message.
    /// </summary>
    /// <exception cref="SchemaException"><c>INVALID_EXPRESSION</c>, saying what is not accepted.</exception>
    public static void Validate(string expression, string clause)
    {
        var depth = 0;
        // The name just read, when nothing but space followed it: what a parenthesis after it calls.
        string? name = null;
        var called = false;
        var afterDot = false;

        for (var i = 0; i < expression.Length; i++)
        {
            var c = expression[i];
            var next = i + 1 < expression.Length ? expression[i + 1] : '\0';

            if (c is ' ' or '\t' or '\n' or '\r' or '\f' or '\v')
            {
                continue;
            }

            if (IsWord(c) && !char.IsAsciiDigit(c))
            {
                var end = i + 1;
                while (end < expression.Length && IsWord(expression[end]))
                {
                    end++;
                }

                name = expression[i..end];
                next = end < expression.Length ? expression[end] : '\0';
                if (next == '\'')
                {
                    throw Refused(expression, clause, $"writes {name}'…'; only plain quoted text ('…') is accepted, and a type before it needs a space");
                }

                if (next == '&' && (name is "u" or "U") && end + 1 < expression.Length && (expression[end + 1] is '\'' or '"'))
                {
                    throw Refused(expression, clause, "writes text with Unicode escapes; only plain quoted text ('…') is accepted");
                }

                if (!afterDot && QueryWords.Contains(name))
                {
                    throw Refused(expression, clause, $"holds a query ('{name}'); it computes over its own tables' columns (a column of that name is written \"{name}\")");
                }

                RefuseCatalogType(name, expression, clause);
                called = !afterDot && (Functions.Contains(name) || BeforeParenthesis.Contains(name));
                afterDot = false;
                i = end - 1;
                continue;
            }

            if (c is '\'' or '"')
            {
                // To the closing quote. A doubled quote is an escape: the scan goes on past it and looks for the next one.
                var end = i + 1;
                while (true)
                {
                    end = expression.IndexOf(c, end);
                    if (end < 0)
                    {
                        throw Refused(expression, clause, "has an unterminated quote");
                    }

                    if (end + 1 >= expression.Length || expression[end + 1] != c)
                    {
                        break;
                    }

                    end += 2;
                }

                name = null;
                afterDot = false;
                if (c == '"')
                {
                    name = expression[i..(end + 1)];
                    called = false;
                    RefuseCatalogType(name[1..^1], expression, clause);
                }

                i = end;
                continue;
            }

            switch (c)
            {
                case '(':
                    if (name is not null && !called)
                    {
                        throw Refused(
                            expression, clause, $"calls {name}(), which is not one of the functions an expression may use (see \"Functions in an expression\" in the API reference)");
                    }

                    depth++;
                    break;

                case ')':
                    depth--;
                    if (depth < 0)
                    {
                        throw Refused(expression, clause, "closes a parenthesis it never opened");
                    }

                    break;

                case ';':
                    throw Refused(expression, clause, "must not contain a statement separator");

                case '-' when next == '-':
                case '/' when next == '*':
                    throw Refused(expression, clause, "must not contain a comment");

                // PostgreSQL reads (value).name as name(value), a call without its parenthesis. A dot belongs between a table
                // and its column, or in a number.
                case '.' when name is null && !(i > 0 && char.IsAsciiDigit(expression[i - 1])) && !char.IsAsciiDigit(next):
                    throw Refused(expression, clause, "puts a '.' after something that is not a table's name");

                case '$':
                    throw Refused(expression, clause, "holds a '$' outside quotes; only plain quoted text ('…') is accepted");

                default:
                    break;
            }

            name = null;
            afterDot = c == '.';
        }

        if (depth != 0)
        {
            throw Refused(expression, clause, $"leaves {depth} parenthesis/parentheses unclosed");
        }
    }

    /// <summary>Whether <paramref name="name"/>, written without quotes, is read as something other than a column.</summary>
    public static bool NeedsQuotes(string name) => QueryWords.Contains(name);

    // What PostgreSQL takes for a character of a name: every character outside ASCII is one.
    private static bool IsWord(char c) => char.IsAsciiLetterOrDigit(c) || c == '_' || c >= 0x80;

    private static void RefuseCatalogType(string name, string expression, string clause)
    {
        if (CatalogTypes.Contains(name))
        {
            throw Refused(expression, clause, $"names '{name}', which looks a name up in the database's catalog");
        }
    }

    private static SchemaException Refused(string expression, string clause, string reason) =>
        new("INVALID_EXPRESSION", $"{clause} expression '{expression}' {reason}.");

    private static FrozenSet<string> Set(params string[] groups) =>
        groups.SelectMany(g => g.Split(' ')).ToFrozenSet(StringComparer.OrdinalIgnoreCase);
}
