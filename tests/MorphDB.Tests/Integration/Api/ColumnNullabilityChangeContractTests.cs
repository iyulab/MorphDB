using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MorphDB.Service.Models.Api;
using MorphDB.Tests.Fixtures;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// Changing whether a column may be empty changes the column, not only what the schema says about it. A table kept
/// as the copy of something else adds a field optional while its rows are written again and requires it once they
/// are: a column made required must hold for every row, and a column made optional must take an empty value.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public sealed class ColumnNullabilityChangeContractTests
{
    private readonly HttpClient _client;

    public ColumnNullabilityChangeContractTests(ApiIntegrationFixture fixture) => _client = fixture.Api.Client;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<string> TableAsync(bool required)
    {
        var table = $"nl_{Guid.NewGuid():N}"[..24];
        var created = await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns =
            [
                new CreateColumnApiRequest { Name = "n", Type = "integer" },
                new CreateColumnApiRequest { Name = "note", Type = "text", Nullable = !required },
            ],
        }, Ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        return table;
    }

    private async Task<HttpResponseMessage> SetNullableAsync(string table, bool nullable)
    {
        var current = await _client.GetFromJsonAsync<JsonElement>($"/api/schema/tables/{table}", Ct);
        return await _client.PatchAsJsonAsync(
            $"/api/schema/tables/{table}/columns/note",
            new UpdateColumnApiRequest { Nullable = nullable, Version = current.GetProperty("version").GetInt32() },
            Ct);
    }

    private async Task<HttpResponseMessage> InsertAsync(string table, int n, string? note) =>
        await _client.PostAsJsonAsync($"/api/data/{table}", new Dictionary<string, object?> { ["n"] = n, ["note"] = note }, Ct);

    private async Task<bool> NullableAsync(string table)
    {
        var current = await _client.GetFromJsonAsync<JsonElement>($"/api/schema/tables/{table}", Ct);
        return current.GetProperty("columns").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "note")
            .GetProperty("nullable").GetBoolean();
    }

    [Fact]
    public async Task Requiring_a_column_a_row_leaves_empty_is_refused_and_changes_nothing()
    {
        var table = await TableAsync(required: false);
        (await InsertAsync(table, 1, null)).IsSuccessStatusCode.Should().BeTrue();

        var refused = await SetNullableAsync(table, nullable: false);

        var said = await refused.Content.ReadAsStringAsync(Ct);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, said);
        said.Should().Contain("COLUMN_HAS_EMPTY_VALUES");
        (await NullableAsync(table)).Should().BeTrue("the refused change left the column as it was");
        (await InsertAsync(table, 2, null)).IsSuccessStatusCode.Should().BeTrue("the column still takes an empty value");
    }

    [Fact]
    public async Task A_column_required_once_every_row_has_a_value_refuses_an_empty_one()
    {
        var table = await TableAsync(required: false);
        (await InsertAsync(table, 1, "set")).IsSuccessStatusCode.Should().BeTrue();

        var required = await SetNullableAsync(table, nullable: false);

        required.IsSuccessStatusCode.Should().BeTrue(await required.Content.ReadAsStringAsync(Ct));
        (await NullableAsync(table)).Should().BeFalse();
        var empty = await InsertAsync(table, 2, null);
        ((int)empty.StatusCode).Should().BeInRange(400, 499, await empty.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_column_made_optional_takes_an_empty_value()
    {
        var table = await TableAsync(required: true);
        (await InsertAsync(table, 1, "set")).IsSuccessStatusCode.Should().BeTrue();

        var optional = await SetNullableAsync(table, nullable: true);

        optional.IsSuccessStatusCode.Should().BeTrue(await optional.Content.ReadAsStringAsync(Ct));
        var empty = await InsertAsync(table, 2, null);
        empty.IsSuccessStatusCode.Should().BeTrue(await empty.Content.ReadAsStringAsync(Ct));
    }
}
