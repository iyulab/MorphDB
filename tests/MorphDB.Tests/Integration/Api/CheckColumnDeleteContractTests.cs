using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MorphDB.Service.Models.Api;
using MorphDB.Tests.Fixtures;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// A CHECK reads the columns it names by their logical names, and the evaluator skips a comparison whose field has no
/// value. Deleting a column another column's CHECK reads would leave that CHECK constraining nothing — the state the
/// declaration gate refuses to store — so the delete is refused, naming the CHECK and the column that carries it, as a
/// delete under a row policy that reads the column is. The column's own CHECK goes with the column.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class CheckColumnDeleteContractTests
{
    private readonly HttpClient _client;

    public CheckColumnDeleteContractTests(ApiIntegrationFixture fixture)
    {
        _client = fixture.Api.Client;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Deleting_a_column_another_columns_check_reads_is_refused_naming_the_check()
    {
        var table = await CreateAsync(
            "chk_del_sib",
            new CreateColumnApiRequest { Name = "low", Type = "integer", Nullable = true },
            new CreateColumnApiRequest { Name = "high", Type = "integer", Nullable = true, Check = "high >= low" });

        await AssertRefusedAsync(await DeleteAsync(table, "low"), "high >= low", "high");

        (await ColumnNamesAsync(table)).Should().Contain("low", "a refused delete changes nothing");
        (await InsertAsync(table, new() { ["low"] = 9, ["high"] = 5 })).StatusCode
            .Should().Be(HttpStatusCode.BadRequest, "the check still constrains");
    }

    [Fact]
    public async Task A_check_that_writes_the_column_in_another_case_holds_the_delete_as_well()
    {
        var table = await CreateAsync(
            "chk_del_case",
            new CreateColumnApiRequest { Name = "low", Type = "integer", Nullable = true },
            new CreateColumnApiRequest { Name = "high", Type = "integer", Nullable = true, Check = "high >= LOW AND high < 100" });

        await AssertRefusedAsync(await DeleteAsync(table, "low"), "high >= LOW AND high < 100", "high");
        (await ColumnNamesAsync(table)).Should().Contain("low");
    }

    [Fact]
    public async Task A_column_whose_own_check_reads_another_goes_with_its_check_and_then_the_other_can_be_deleted()
    {
        var table = await CreateAsync(
            "chk_del_own",
            new CreateColumnApiRequest { Name = "low", Type = "integer", Nullable = true, Check = "low >= 0" },
            new CreateColumnApiRequest { Name = "high", Type = "integer", Nullable = true, Check = "high >= low" });

        (await DeleteAsync(table, "high")).StatusCode.Should().Be(HttpStatusCode.NoContent, "a column's own check goes with it");
        (await DeleteAsync(table, "low")).StatusCode.Should().Be(HttpStatusCode.NoContent, "its own check reads only itself");
        (await ColumnNamesAsync(table)).Should().NotContain(["low", "high"]);
    }

    [Fact]
    public async Task A_quoted_literal_that_reads_like_the_column_does_not_hold_the_delete()
    {
        var table = await CreateAsync(
            "chk_del_lit",
            new CreateColumnApiRequest { Name = "status", Type = "text", Nullable = true },
            new CreateColumnApiRequest { Name = "note", Type = "text", Nullable = true, Check = "note != 'status'" });

        (await DeleteAsync(table, "status")).StatusCode.Should().Be(HttpStatusCode.NoContent, "the literal is a value, not the column");
        (await InsertAsync(table, new() { ["note"] = "status" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Clearing_the_check_that_reads_a_column_lets_the_column_be_deleted()
    {
        var table = await CreateAsync(
            "chk_del_clr",
            new CreateColumnApiRequest { Name = "low", Type = "integer", Nullable = true },
            new CreateColumnApiRequest { Name = "high", Type = "integer", Nullable = true, Check = "high >= low" });

        var current = await _client.GetFromJsonAsync<JsonElement>($"/api/schema/tables/{table}", Ct);
        (await _client.PatchAsJsonAsync(
            $"/api/schema/tables/{table}/columns/high",
            new UpdateColumnApiRequest { Check = " ", Version = current.GetProperty("version").GetInt32() },
            Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await DeleteAsync(table, "low")).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    private static async Task AssertRefusedAsync(HttpResponseMessage refused, string check, string carrier)
    {
        var text = await refused.Content.ReadAsStringAsync(Ct);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        var error = JsonElement.Parse(text);
        error.GetProperty("code").GetString().Should().Be("COLUMN_USED_BY_CHECK");
        error.GetProperty("message").GetString().Should().Contain(check).And.Contain($"'{carrier}'");
        PhysicalNameGuard.FindPhysicalNames(text).Should().BeEmpty("the refusal must not carry a physical name");
    }

    private static string Name(string prefix) => $"{prefix}_{Guid.NewGuid():N}"[..24];

    private async Task<string> CreateAsync(string prefix, params CreateColumnApiRequest[] columns)
    {
        var table = Name(prefix);
        var response = await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest { Name = table, Columns = [.. columns] }, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return table;
    }

    private Task<HttpResponseMessage> DeleteAsync(string table, string column) =>
        _client.DeleteAsync($"/api/schema/tables/{table}/columns/{Uri.EscapeDataString(column)}", Ct);

    private async Task<List<string?>> ColumnNamesAsync(string table)
    {
        var current = await _client.GetFromJsonAsync<JsonElement>($"/api/schema/tables/{table}", Ct);
        return [.. current.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString())];
    }

    private Task<HttpResponseMessage> InsertAsync(string table, Dictionary<string, object?> row) =>
        _client.PostAsJsonAsync($"/api/data/{table}", row, Ct);
}
