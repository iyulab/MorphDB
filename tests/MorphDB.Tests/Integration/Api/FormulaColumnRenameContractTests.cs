using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MorphDB.Core.Abstractions;
using MorphDB.Core.Models;
using MorphDB.Service.Models.Api;
using MorphDB.Tests.Fixtures;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// A formula names the columns it computes over by their logical names, exactly, and every read of a table computes
/// every formula column of it. A rename that left a formula naming the old name would leave every read of the table
/// refused; a delete would do the same. So a rename rewrites every formula of the table that names the column — only the
/// name as a column reference changes, a string literal that reads the same is left alone — and a delete is refused while
/// a formula names the column.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class FormulaColumnRenameContractTests
{
    private readonly ApiIntegrationFixture _fixture;
    private readonly HttpClient _client;

    public FormulaColumnRenameContractTests(ApiIntegrationFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Api.Client;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("qty_ordered", "IF({price} > 0, {price} * qty_ordered, 0)")]
    [InlineData("Quantity", "IF({price} > 0, {price} * Quantity, 0)")]
    [InlineData("ordered qty", "IF({price} > 0, {price} * {ordered qty}, 0)")]
    public async Task Renaming_a_column_a_formula_names_keeps_the_table_readable_and_the_formula_computing(string newName, string rewritten)
    {
        var table = await CreateAsync("fx_ren");
        (await _client.PostAsJsonAsync($"/api/data/{table}", new { price = 3, quantity = 4, note = "quantity" }, Ct)).EnsureSuccessStatusCode();

        var renamed = await PatchAsync(table, "quantity", newName);
        renamed.StatusCode.Should().Be(HttpStatusCode.OK, await renamed.Content.ReadAsStringAsync(Ct));

        (await TotalAsync(table)).Should().Be(12);
        (await FormulaOfAsync(table, "line_total")).Should().Be(rewritten);
        (await FormulaOfAsync(table, "label")).Should().Be("CONCAT('quantity', {note})", "a string literal is a value, not the column");
    }

    [Fact]
    public async Task Renaming_through_the_schema_manager_rewrites_the_formulas_as_well()
    {
        var table = await CreateAsync("fx_mgr");
        (await _client.PostAsJsonAsync($"/api/data/{table}", new { price = 3, quantity = 4 }, Ct)).EnsureSuccessStatusCode();

        using (var scope = _fixture.Api.Services.CreateScope())
        {
            var schema = scope.ServiceProvider.GetRequiredService<ISchemaManager>();
            var metadata = (await schema.GetTableAsync(_fixture.Api.ProjectId, table, Ct))!;
            await schema.RenameColumnAsync(new RenameColumnRequest
            {
                ColumnId = metadata.Columns.Single(c => c.LogicalName == "price").ColumnId,
                NewLogicalName = "unit_price",
                ExpectedVersion = metadata.SchemaVersion,
            }, Ct);
        }

        (await TotalAsync(table)).Should().Be(12);
        (await FormulaOfAsync(table, "line_total")).Should().Be("IF({unit_price} > 0, {unit_price} * quantity, 0)");
    }

    [Fact]
    public async Task Deleting_a_column_a_formula_names_is_refused_naming_the_formula()
    {
        var table = await CreateAsync("fx_del");
        (await _client.PostAsJsonAsync($"/api/data/{table}", new { price = 3, quantity = 4 }, Ct)).EnsureSuccessStatusCode();

        var refused = await _client.DeleteAsync($"/api/schema/tables/{table}/columns/quantity", Ct);
        var text = await refused.Content.ReadAsStringAsync(Ct);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        var error = JsonElement.Parse(text);
        error.GetProperty("code").GetString().Should().Be("COLUMN_USED_BY_FORMULA");
        error.GetProperty("message").GetString().Should().Contain("line_total");
        PhysicalNameGuard.FindPhysicalNames(text).Should().BeEmpty("the refusal must not carry a physical name");

        (await TotalAsync(table)).Should().Be(12, "a refused delete changes nothing");

        (await _client.DeleteAsync($"/api/schema/tables/{table}/columns/line_total", Ct)).StatusCode
            .Should().Be(HttpStatusCode.NoContent, "a formula column can itself be deleted");
        (await _client.DeleteAsync($"/api/schema/tables/{table}/columns/quantity", Ct)).StatusCode
            .Should().Be(HttpStatusCode.NoContent, "once no formula names it");
        (await _client.GetAsync($"/api/data/{table}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<string> CreateAsync(string prefix)
    {
        var table = $"{prefix}_{Guid.NewGuid():N}"[..24];
        var response = await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns =
            [
                new CreateColumnApiRequest { Name = "price", Type = "integer", Nullable = true },
                new CreateColumnApiRequest { Name = "quantity", Type = "integer", Nullable = true },
                new CreateColumnApiRequest { Name = "note", Type = "text", Nullable = true },
                new CreateColumnApiRequest
                {
                    Name = "line_total", Type = "integer",
                    Formula = new FormulaConfigApiRequest { Formula = "IF({price} > 0, {price} * quantity, 0)", ReturnType = "integer" },
                },
                new CreateColumnApiRequest
                {
                    Name = "label", Type = "text",
                    Formula = new FormulaConfigApiRequest { Formula = "CONCAT('quantity', {note})", ReturnType = "text" },
                },
            ],
        }, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return table;
    }

    private async Task<HttpResponseMessage> PatchAsync(string table, string column, string name)
    {
        var current = await _client.GetFromJsonAsync<JsonElement>($"/api/schema/tables/{table}", Ct);
        return await _client.PatchAsJsonAsync(
            $"/api/schema/tables/{table}/columns/{column}",
            new UpdateColumnApiRequest { Name = name, Version = current.GetProperty("version").GetInt32() },
            Ct);
    }

    private async Task<long> TotalAsync(string table)
    {
        var response = await _client.GetAsync($"/api/data/{table}", Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return JsonElement.Parse(text).GetProperty("data")[0].GetProperty("data").GetProperty("line_total").GetInt64();
    }

    private async Task<string?> FormulaOfAsync(string table, string column)
    {
        var current = await _client.GetFromJsonAsync<JsonElement>($"/api/schema/tables/{table}", Ct);
        return current.GetProperty("columns").EnumerateArray()
            .Single(c => c.GetProperty("name").GetString() == column)
            .GetProperty("formula").GetProperty("formula").GetString();
    }
}
