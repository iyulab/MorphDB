using System.Text.RegularExpressions;
using MorphDB.Core.Exceptions;
using MorphDB.Npgsql.Infrastructure;

namespace MorphDB.Tests.Unit.Infrastructure;

/// <summary>What an expression written into SQL may hold: the columns of its row, operators, and functions known to compute from their arguments.</summary>
[Trait("Category", "Unit")]
public class InlineExpressionValidatorTests
{
    [Theory]
    [InlineData("upper(note)")]
    [InlineData("CONCAT(first_name, ' ', last_name)")]
    [InlineData("CASE WHEN note = 'price' THEN 0 ELSE price + t.price END")]
    [InlineData("status = 'a)b' AND note <> 'it''s; -- /* $1 select'")]
    [InlineData("owner = {{user_id}} OR team = {{claims.team}}")]
    [InlineData("\"owner_id\" IS NOT NULL OR \"select\" = 1 OR t.table = 2")]
    [InlineData("orders.note = \"lines\".note")]
    [InlineData("status IN ('open', 'held') AND (qty > .5 OR qty < 1.) AND NOT (done)")]
    [InlineData("sum(price * qty) FILTER (WHERE done) OVER (PARTITION BY customer ORDER BY at)")]
    [InlineData("CAST(price AS numeric(10, 2))::text || at::timestamp(0)::text")]
    [InlineData("extract(year FROM at) = 2026 AND at > now() - interval '7 days' AND at < date '2030-01-01'")]
    [InlineData("tags[1] = 'x' AND doc -> 'a' ->> 'b' = 'c' AND doc @> '{\"a\":1}'::jsonb")]
    [InlineData("percentile_cont(0.5) WITHIN GROUP (ORDER BY price)")]
    [InlineData("이름 = '홍' AND COALESCE (금액, 0) > 1e3")]
    [InlineData("selected = tables")]
    public void An_expression_over_the_row_is_accepted(string expression)
    {
        var act = () => InlineExpressionValidator.Validate(expression, "View column");

        act.Should().NotThrow();
    }

    [Theory]
    // A query
    [InlineData("(SELECT 1)")]
    [InlineData("(sElEcT 1)")]
    [InlineData("(TABLE t)")]
    [InlineData("(1select 1)")]
    [InlineData("(VALUES (1))")]
    [InlineData("(WITH x AS (DELETE FROM t RETURNING 1) TABLE x)")]
    // A function that is not listed, however the call is written
    [InlineData("pg_read_file('PG_VERSION')")]
    [InlineData("query_to_xml ('x', true, false, '')")]
    [InlineData("set_config('a', 'b', false)")]
    [InlineData("current_setting('a')")]
    [InlineData("pg_sleep(10)")]
    [InlineData("nextval('s')")]
    [InlineData("pg_catalog.pg_read_file('PG_VERSION')")]
    [InlineData("pg_catalog . upper(note)")]
    [InlineData("\"pg_read_file\"('PG_VERSION')")]
    [InlineData("\"upper\"(note)")]
    [InlineData("(note).pg_read_file")]
    [InlineData("(note) . \"pg_read_file\"")]
    [InlineData("tags[1].pg_read_file")]
    [InlineData("'PG_VERSION'.pg_read_file")]
    [InlineData("{{email}}.pg_read_file")]
    // A name looked up in the catalog
    [InlineData("'users'::regclass = 1")]
    [InlineData("CAST(note AS RegRole) = 1")]
    [InlineData("note::pg_catalog.regclass = 1")]
    [InlineData("note::\"regproc\" = 1")]
    // Text quoted in a form that ends by another rule
    [InlineData("note = E'\\'' || (note) || ''")]
    [InlineData("note = e'a'")]
    [InlineData("note = B'1'")]
    [InlineData("note = U&'\\0027'")]
    [InlineData("u&\"note\" = 1")]
    [InlineData("note = $$a$$")]
    [InlineData("note = $t$'$t$")]
    [InlineData("note = $1")]
    // Out of the clause
    [InlineData("true) OR (true")]
    [InlineData("(true")]
    [InlineData("true; DROP TABLE t")]
    [InlineData("true -- rest")]
    [InlineData("true /* rest */")]
    [InlineData("note = 'a")]
    [InlineData("\"note = 1")]
    public void Anything_else_is_refused(string expression)
    {
        var act = () => InlineExpressionValidator.Validate(expression, "View column");

        act.Should().Throw<SchemaException>().Which.ErrorCode.Should().Be("INVALID_EXPRESSION");
    }

    [Fact]
    public void The_reference_lists_exactly_the_functions_an_expression_may_call()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "MorphDB.sln")))
        {
            root = root.Parent;
        }

        var reference = File.ReadAllText(Path.Combine(root!.FullName, "docs", "API.md"));
        var section = reference[reference.IndexOf("#### Functions in an expression", StringComparison.Ordinal)..];
        var rows = section[..section.IndexOf("\n---", StringComparison.Ordinal)].Split('\n').Where(l => l.StartsWith("| ", StringComparison.Ordinal));
        var listed = rows.SelectMany(r => Regex.Matches(r, "`([a-z0-9_]+)`").Select(m => m.Groups[1].Value));

        listed.Should().BeEquivalentTo(InlineExpressionValidator.Functions);
    }
}
