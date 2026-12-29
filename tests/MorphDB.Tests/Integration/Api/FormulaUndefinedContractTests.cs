using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MorphDB.Service.Models.Api;
using MorphDB.Tests.Fixtures;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// What a formula column is where its arithmetic has no result, and what a division of two integers is. One row nobody
/// can compute refuses every read of the table unless the column is declared to be empty there.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class FormulaUndefinedContractTests
{
    private readonly HttpClient _client;

    public FormulaUndefinedContractTests(ApiIntegrationFixture fixture) => _client = fixture.Api.Client;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<string> TableAsync(string formula, string returnType, string? onUndefined)
    {
        var table = $"fu_{Guid.NewGuid():N}"[..24];
        (await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns =
            [
                new CreateColumnApiRequest { Name = "a", Type = "integer", Nullable = true },
                new CreateColumnApiRequest { Name = "b", Type = "integer", Nullable = true },
                new CreateColumnApiRequest { Name = "word", Type = "text", Nullable = true },
                new CreateColumnApiRequest
                {
                    Name = "f", Type = returnType, Nullable = true,
                    Formula = new FormulaConfigApiRequest { Formula = formula, ReturnType = returnType, OnUndefined = onUndefined },
                },
            ],
        }, Ct)).EnsureSuccessStatusCode();
        return table;
    }

    private async Task<List<JsonElement>> ReadAsync(string table)
    {
        var body = JsonElement.Parse(await _client.GetStringAsync($"/api/data/{table}?orderBy=a:asc", Ct));
        return [.. body.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("data").GetProperty("f"))];
    }

    [Theory]
    [InlineData("{a} / {b}", 7, 2, 1, 0)]
    [InlineData("MOD({a}, {b})", 7, 2, 1, 0)]
    [InlineData("SQRT({b})", 7, 4, 1, -1)]
    [InlineData("LOG({b})", 7, 2, 1, 0)]
    [InlineData("LOG10({b})", 7, 2, 1, -3)]
    [InlineData("POWER({b}, 0.5)", 7, 2, 1, -2)]
    [InlineData("POWER({b}, 0 - {a})", 7, 2, 1, 0)]
    public async Task A_row_the_formula_has_no_result_for_is_empty_when_the_column_says_so(string formula, int a, int b, int undefinedA, int undefinedB)
    {
        var empty = await TableAsync(formula, "decimal", "null");
        var refused = await TableAsync(formula, "decimal", onUndefined: null);
        foreach (var table in new[] { empty, refused })
        {
            (await _client.PostAsJsonAsync($"/api/data/{table}", new { a, b }, Ct)).EnsureSuccessStatusCode();
            (await _client.PostAsJsonAsync($"/api/data/{table}", new { a = undefinedA, b = undefinedB }, Ct)).EnsureSuccessStatusCode();
        }

        var values = await ReadAsync(empty);
        values[0].ValueKind.Should().Be(JsonValueKind.Null);
        values[1].ValueKind.Should().Be(JsonValueKind.Number);

        // The same rows refuse the read of the column that did not say so, naming it, and only that column.
        var response = await _client.GetAsync($"/api/data/{refused}", Ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        JsonElement.Parse(await response.Content.ReadAsStringAsync(Ct)).GetProperty("details").TryGetProperty("f", out _).Should().BeTrue();
        (await _client.GetAsync($"/api/data/{refused}?select=a,b", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        // A count over a condition on it is the same read.
        var aggregate = await _client.PostAsJsonAsync($"/api/data/{refused}/aggregate",
            new { aggregations = new[] { new { function = "sum", column = "f", alias = "total" } } }, Ct);
        aggregate.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await aggregate.Content.ReadAsStringAsync(Ct)).Should().Contain("'f'");
    }

    [Theory]
    [InlineData("{a} / {b}", "decimal", "3.5")]
    [InlineData("{a} / {b} * 2", "decimal", "7")]
    [InlineData("{a} / {b}", "integer", "3")]
    [InlineData("ROUND({a} / {b}, {b} / 2)", "decimal", "3.5")]
    [InlineData("LENGTH(LEFT({word}, {a} / {b}))", "decimal", "3")]
    public async Task Integers_divided_keep_the_fraction_when_the_formula_returns_a_decimal(string formula, string returnType, string expected)
    {
        var table = await TableAsync(formula, returnType, onUndefined: null);
        (await _client.PostAsJsonAsync($"/api/data/{table}", new { a = 7, b = 2, word = "abcdefg" }, Ct)).EnsureSuccessStatusCode();

        (await ReadAsync(table)).Single().GetDecimal().Should().Be(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task The_declaration_is_read_back_and_an_unknown_value_is_refused()
    {
        var table = await TableAsync("{a} / {b}", "decimal", "null");
        (await _client.GetStringAsync($"/api/schema/tables/{table}", Ct)).Should().Contain("\"onUndefined\":\"null\"");

        // A rename rewrites the formula and keeps the rest of its declaration.
        var version = JsonElement.Parse(await _client.GetStringAsync($"/api/schema/tables/{table}", Ct)).GetProperty("version").GetInt32();
        (await _client.PatchAsJsonAsync($"/api/schema/tables/{table}/columns/b", new { name = "divisor", version }, Ct)).EnsureSuccessStatusCode();
        (await _client.GetStringAsync($"/api/schema/tables/{table}", Ct)).Should().Contain("{divisor}").And.Contain("\"onUndefined\":\"null\"");

        var refused = await _client.PostAsJsonAsync($"/api/schema/tables/{table}/columns", new AddColumnApiRequest
        {
            Name = "g",
            Type = "decimal",
            Formula = new FormulaConfigApiRequest { Formula = "{a} / 2", ReturnType = "decimal", OnUndefined = "zero" },
        }, Ct);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain("onUndefined");
    }
}
