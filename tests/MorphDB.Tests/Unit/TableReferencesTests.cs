using MorphDB.Core.Models;
using MorphDB.Npgsql.Infrastructure;

namespace MorphDB.Tests.Unit;

/// <summary>What of a view's definition names a table, as the view's translation reads it.</summary>
public class TableReferencesTests
{
    private static readonly HashSet<string> Columns = ["code", "unit price"];

    private static ViewDefinition Over(string baseTable, string expression) => new()
    {
        BaseTable = baseTable,
        Columns = [new ViewColumnSpec { Expression = expression, Alias = "a" }],
    };

    [Theory]
    [InlineData("items.code", "goods", "goods.code")]
    [InlineData("\"items\".\"unit price\" * 2", "goods", "goods.\"unit price\" * 2")]
    [InlineData("items.code", "new goods", "\"new goods\".code")]
    [InlineData("items.lower(items.code)", "goods", "items.lower(goods.code)")]   // a function in a schema of that name
    [InlineData("other.code || 'items.code' || items", "goods", "other.code || 'items.code' || items")]
    public void An_expression_names_the_table_before_one_of_its_columns(string expression, string to, string expected) =>
        TableReferences.Rename(Over("items", expression), "items", to, Columns).Columns.Single().Expression.Should().Be(expected);

    [Theory]
    [InlineData("goods.code", true)]
    [InlineData("goods.lower(code)", false)]
    [InlineData("'goods.code'", false)]
    [InlineData("goods", false)]
    public void A_name_is_in_use_where_it_stands_before_a_column(string expression, bool used) =>
        TableReferences.Qualifies(Over("items", expression), "goods", Columns).Should().Be(used);
}
