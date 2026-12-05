using MorphDB.Core.Formula;

namespace MorphDB.Tests.Unit;

/// <summary>
/// A rename rewrites a formula's references to the column and nothing else: a reference keeps its form where the new
/// name can be written so, a string literal and a longer name that starts the same are left alone, and a name matches
/// exactly, as a formula is resolved.
/// </summary>
public class FormulaRenameColumnTests
{
    [Theory]
    [InlineData("{qty} * 2", "qty", "amount", "{amount} * 2")]
    [InlineData("qty * 2", "qty", "amount", "amount * 2")]
    [InlineData("  qty+{qty}", "qty", "amount", "  amount+{amount}")]
    [InlineData("IF(qty > 0, qty, 0)", "qty", "amount", "IF(amount > 0, amount, 0)")]
    [InlineData("CONCAT('qty', \"qty\", {qty})", "qty", "amount", "CONCAT('qty', \"qty\", {amount})")]
    [InlineData("qty_total + qty", "qty", "amount", "qty_total + amount")]
    [InlineData("{qty total} + qty", "qty", "amount", "{qty total} + amount")]
    [InlineData("Qty + qty", "qty", "amount", "Qty + amount")]
    [InlineData("qty * 2", "qty", "Qty", "Qty * 2")]
    [InlineData("qty * 2", "qty", "ordered qty", "{ordered qty} * 2")]
    [InlineData("qty * 2", "qty", "and", "{and} * 2")]
    [InlineData("qty * 2", "qty", "true", "{true} * 2")]
    [InlineData("qty * 2", "qty", "2nd", "{2nd} * 2")]
    [InlineData("{qty} * 2", "qty", "a}b\\c", "{a\\}b\\\\c} * 2")]
    [InlineData("price * 2", "qty", "amount", "price * 2")]
    public void Only_the_references_to_the_column_change(string formula, string from, string to, string expected)
    {
        FormulaParser.TryRenameColumn(formula, from, to, out var renamed).Should().BeTrue();
        renamed.Should().Be(expected);
    }

    [Fact]
    public void A_name_written_in_braces_with_escapes_reads_back_as_the_name()
    {
        FormulaParser.TryRenameColumn("{qty} * 2", "qty", "a}b\\c", out var renamed).Should().BeTrue();
        new FormulaParser().Parse(renamed).ColumnReferences.Should().Equal("a}b\\c");
    }
}
