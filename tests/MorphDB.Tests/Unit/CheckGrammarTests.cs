using MorphDB.Core.Models;
using MorphDB.Npgsql.Infrastructure;

namespace MorphDB.Tests.Unit;

/// <summary>
/// The CHECK grammar has one definition (§3.10-C1): what <c>CheckGrammar</c> accepts is exactly
/// what the evaluator can enforce. Accepting more would store constraints that constrain nothing.
/// </summary>
public class CheckGrammarTests
{
    [Theory]
    [InlineData("age > 0")]
    [InlineData("age >= 0")]
    [InlineData("price <= 10000")]
    [InlineData("status = 'active'")]
    [InlineData("status != 'banned'")]
    [InlineData("status <> 'banned'")]
    [InlineData("end_date > start_date")]
    [InlineData("email MATCHES '^[^@]+@[^@]+$'")]
    [InlineData("code matches '^[A-Z]+$'")]
    [InlineData("age >= 0 AND age <= 150")]
    [InlineData("status = 'active' OR status = 'pending'")]
    [InlineData("(age > 0 AND age < 100) OR status = 'exempt'")]
    [InlineData("status = 'a)b'")]
    public void The_evaluatable_forms_are_accepted(string expression) =>
        CheckGrammar.IsSupported(expression).Should().BeTrue();

    [Theory]
    [InlineData("name ~ '^[a-z]+$'")]            // PostgreSQL regex operator — use MATCHES
    [InlineData("status IN ('a', 'b')")]
    [InlineData("length(name) > 3")]
    [InlineData("age BETWEEN 0 AND 150")]
    [InlineData("name IS NOT NULL")]
    [InlineData("age > 0; DROP TABLE t_people")]
    [InlineData("age > 0 -- ")]
    [InlineData("(age > 0")]
    [InlineData("")]
    public void What_the_evaluator_cannot_enforce_is_refused(string expression) =>
        CheckGrammar.IsSupported(expression).Should().BeFalse();

    [Fact]
    public void The_rejection_names_the_expression_and_the_supported_forms()
    {
        var act = () => CheckGrammar.EnsureSupported("length(name) > 3");

        act.Should().Throw<ArgumentException>()
            .WithMessage("*length(name) > 3*")
            .WithMessage("*Supported CHECK forms*");
    }

    private static readonly (string, MorphDataType)[] Columns =
    [
        ("qty", MorphDataType.Integer), ("price", MorphDataType.Decimal), ("done", MorphDataType.Boolean),
        ("code", MorphDataType.Text), ("email", MorphDataType.Email), ("due", MorphDataType.Date),
        ("at", MorphDataType.DateTime), ("owner", MorphDataType.Uuid), ("meta", MorphDataType.Json),
    ];

    [Theory]
    [InlineData("qty > 0")]
    [InlineData("qty > '5'")]                     // a quoted number is still a number to a number column
    [InlineData("price <= 10.50")]
    [InlineData("done = true")]
    [InlineData("done != 'false'")]
    [InlineData("code = '007'")]
    [InlineData("email MATCHES '^[^@]+@[^@]+$'")]
    [InlineData("due > '2026-01-01'")]
    [InlineData("at >= due")]                      // a date and an instant are both moments
    [InlineData("qty < price")]
    [InlineData("owner != '00000000-0000-0000-0000-000000000000'")]
    [InlineData("_created_at > '2026-01-01'")]     // a system column is not typed here
    [InlineData("qty > 0 AND (code = 'a' OR done = false)")]
    public void A_check_the_column_types_can_hold_is_accepted(string expression) =>
        FluentActions.Invoking(() => CheckGrammar.EnsureTypesFit(expression, Columns)).Should().NotThrow();

    [Theory]
    [InlineData("done = 1", "'done' is boolean and 1 is not a value of that type")]
    [InlineData("qty > 'abc'", "'qty' is integer and 'abc' is not a value of that type")]
    [InlineData("qty > true", "'qty' is integer")]
    [InlineData("code > 0", "(quote it)")]
    [InlineData("due > 20260101", "'due' is date")]
    [InlineData("due > 'soon'", "'due' is date")]
    [InlineData("owner = 'abc'", "'owner' is uuid")]
    [InlineData("meta > 0", "'meta' is json")]
    [InlineData("qty = null", "a comparison with null")]
    [InlineData("due > qty", "'due' is date and 'qty' is integer")]
    [InlineData("code = qty", "'code' is text and 'qty' is integer")]
    [InlineData("qty MATCHES '^1'", "MATCHES reads text")]
    [InlineData("due MATCHES '^2026'", "MATCHES reads text")]
    [InlineData("code MATCHES '['", "is not a regular expression")]
    [InlineData("qty > 0 AND done = 1", "'done' is boolean")]
    public void A_check_with_a_part_that_lets_values_through_unchecked_is_refused(string expression, string says) =>
        FluentActions.Invoking(() => CheckGrammar.EnsureTypesFit(expression, Columns))
            .Should().Throw<ArgumentException>()
            .WithMessage($"*{expression}*lets values through unchecked*")
            .WithMessage($"*{says}*");

    [Theory]
    [InlineData("qty > 0", "qty", "amount", "amount > 0")]
    [InlineData("high >= low", "low", "floor", "high >= floor")]
    [InlineData("QTY > 0 AND qty < 10", "qty", "amount", "amount > 0 AND amount < 10")]     // a field is looked up in any case
    [InlineData("status != 'status'", "status", "state", "state != 'status'")]             // a quoted literal is a value
    [InlineData("code MATCHES '^code'", "code", "sku", "sku MATCHES '^code'")]              // and so is a pattern
    [InlineData("( lo < 5 )  OR (hi>lo)", "lo", "floor", "( floor < 5 )  OR (hi>floor)")]  // nothing else moves
    [InlineData("status = 'a AND lo > 0'", "lo", "floor", "status = 'a AND lo > 0'")]
    [InlineData("qty > 0", "price", "cost", "qty > 0")]                                    // a check that does not read it is as it was
    public void A_rename_rewrites_the_fields_a_check_reads_and_nothing_else(string expression, string from, string to, string expected)
    {
        CheckGrammar.TryRenameField(expression, from, to, out var renamed).Should().BeTrue();
        renamed.Should().Be(expected);
    }

    [Theory]
    [InlineData("high >= low", "low mark")]   // a space is no part of a field
    [InlineData("high >= low", "null")]       // these would be read as literals
    [InlineData("high >= low", "true")]
    [InlineData("high >= low", "5")]
    [InlineData("high = low AND high > 0", "and")]   // a keyword would split the expression elsewhere
    public void A_name_a_check_cannot_read_as_a_field_is_not_written_into_it(string expression, string to) =>
        CheckGrammar.TryRenameField(expression, "low", to, out _).Should().BeFalse();
}
