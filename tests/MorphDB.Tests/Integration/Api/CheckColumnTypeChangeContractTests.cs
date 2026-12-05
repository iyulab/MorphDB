using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MorphDB.Service.Models.Api;
using MorphDB.Tests.Fixtures;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// A change to a column changes only the fields it gives. A change of type that does not give <c>check</c> keeps the
/// column's CHECK — the type gate reads that CHECK against the new type precisely because it stays — and a blank
/// <c>check</c> is the way to clear it.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class CheckColumnTypeChangeContractTests
{
    private readonly HttpClient _client;

    public CheckColumnTypeChangeContractTests(ApiIntegrationFixture fixture)
    {
        _client = fixture.Api.Client;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("decimal")]
    [InlineData("integer")]
    public async Task A_type_change_without_a_check_keeps_the_columns_own_check_constraining(string type)
    {
        var table = await CreateAsync("chk_ty_own", new CreateColumnApiRequest { Name = "qty", Type = "integer", Check = "qty > 0" });

        var changed = await PatchAsync(table, "qty", type: type);
        changed.StatusCode.Should().Be(HttpStatusCode.OK, await changed.Content.ReadAsStringAsync(Ct));

        (await CheckOfAsync(table, "qty")).Should().Be("qty > 0");
        (await InsertAsync(table, new() { ["qty"] = -1 })).StatusCode.Should().Be(HttpStatusCode.BadRequest, "the check still constrains");
        (await InsertAsync(table, new() { ["qty"] = 3 })).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task A_rename_with_a_type_change_keeps_the_columns_own_check_under_the_new_name()
    {
        var table = await CreateAsync("chk_ty_ren", new CreateColumnApiRequest { Name = "qty", Type = "integer", Check = "qty > 0" });

        var changed = await PatchAsync(table, "qty", name: "amount", type: "decimal");
        changed.StatusCode.Should().Be(HttpStatusCode.OK, await changed.Content.ReadAsStringAsync(Ct));

        (await CheckOfAsync(table, "amount")).Should().Be("amount > 0");
        (await InsertAsync(table, new() { ["amount"] = -1 })).StatusCode.Should().Be(HttpStatusCode.BadRequest, "the check still constrains");
        (await InsertAsync(table, new() { ["amount"] = 3 })).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("")]
    public async Task A_type_change_with_a_blank_check_clears_it_and_with_a_new_check_replaces_it(string blank)
    {
        var table = await CreateAsync("chk_ty_clr", new CreateColumnApiRequest { Name = "qty", Type = "integer", Check = "qty > 0" });

        (await PatchAsync(table, "qty", type: "decimal", check: "qty > 10")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await CheckOfAsync(table, "qty")).Should().Be("qty > 10");
        (await InsertAsync(table, new() { ["qty"] = 5 })).StatusCode.Should().Be(HttpStatusCode.BadRequest, "the new check constrains");

        (await PatchAsync(table, "qty", type: "text", check: blank)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await CheckOfAsync(table, "qty")).Should().BeNullOrWhiteSpace();
        (await InsertAsync(table, new() { ["qty"] = "5" })).StatusCode.Should().Be(HttpStatusCode.Created, "a blank check clears it");
    }

    private static string Name(string prefix) => $"{prefix}_{Guid.NewGuid():N}"[..24];

    private async Task<string> CreateAsync(string prefix, params CreateColumnApiRequest[] columns)
    {
        var table = Name(prefix);
        var response = await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest { Name = table, Columns = [.. columns] }, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return table;
    }

    private async Task<HttpResponseMessage> PatchAsync(string table, string column, string? name = null, string? type = null, string? check = null)
    {
        var current = await _client.GetFromJsonAsync<JsonElement>($"/api/schema/tables/{table}", Ct);
        return await _client.PatchAsJsonAsync(
            $"/api/schema/tables/{table}/columns/{Uri.EscapeDataString(column)}",
            new UpdateColumnApiRequest { Name = name, Type = type, Check = check, Version = current.GetProperty("version").GetInt32() },
            Ct);
    }

    private async Task<string?> CheckOfAsync(string table, string column)
    {
        var current = await _client.GetFromJsonAsync<JsonElement>($"/api/schema/tables/{table}", Ct);
        var match = current.GetProperty("columns").EnumerateArray().Single(c => c.GetProperty("name").GetString() == column);
        return match.TryGetProperty("check", out var check) && check.ValueKind == JsonValueKind.String ? check.GetString() : null;
    }

    private Task<HttpResponseMessage> InsertAsync(string table, Dictionary<string, object?> row) =>
        _client.PostAsJsonAsync($"/api/data/{table}", row, Ct);
}
