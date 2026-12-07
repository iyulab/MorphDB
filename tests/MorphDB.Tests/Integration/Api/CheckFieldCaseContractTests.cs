using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MorphDB.Service.Controllers;
using MorphDB.Service.Models.Api;
using MorphDB.Tests.Fixtures;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// A CHECK may name a column in another case than the column was declared with: the declaration accepts it, and a rename
/// and a delete find it. A write has to find the same column, or the comparison is with nothing and every value passes.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class CheckFieldCaseContractTests
{
    private readonly HttpClient _client;

    public CheckFieldCaseContractTests(ApiIntegrationFixture fixture) => _client = fixture.Api.Client;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_insert_meets_a_check_that_names_its_columns_in_another_case()
    {
        var table = await CreateAsync("high >= LOW AND HIGH < 100");

        (await InsertAsync(table, low: 9, high: 5)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "5 is below the low of 9");
        (await InsertAsync(table, low: 1, high: 100)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "the column's own name is found too");
        (await InsertAsync(table, low: 1, high: 5)).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Theory]
    [InlineData("low", 9)]
    [InlineData("high", 0)]
    public async Task An_update_of_one_of_the_columns_is_judged_with_the_stored_other(string column, int value)
    {
        var table = await CreateAsync("high >= LOW");
        var created = await InsertAsync(table, low: 1, high: 5);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString();
        var change = new Dictionary<string, object?> { [column] = value };

        var single = await _client.PatchAsJsonAsync($"/api/data/{table}/{id}", change, Ct);
        single.StatusCode.Should().Be(HttpStatusCode.BadRequest, await single.Content.ReadAsStringAsync(Ct));

        var bulk = await _client.PatchAsJsonAsync($"/api/batch/data/{table}", new BulkUpdateRequest { Data = change, Filter = ["high:eq:5"] }, Ct);
        var refusal = await bulk.Content.ReadAsStringAsync(Ct);
        bulk.StatusCode.Should().Be(HttpStatusCode.BadRequest, refusal);
        refusal.Should().Contain("violate").And.Contain("LOW", "the CHECK is what refuses it");
    }

    private async Task<string> CreateAsync(string check)
    {
        var table = $"chk_case_{Guid.NewGuid():N}"[..24];
        var response = await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns =
            [
                new CreateColumnApiRequest { Name = "low", Type = "integer", Nullable = true },
                new CreateColumnApiRequest { Name = "high", Type = "integer", Nullable = true, Check = check },
            ],
        }, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return table;
    }

    private Task<HttpResponseMessage> InsertAsync(string table, int low, int high) =>
        _client.PostAsJsonAsync($"/api/data/{table}", new Dictionary<string, object?> { ["low"] = low, ["high"] = high }, Ct);
}
