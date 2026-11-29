using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MorphDB.Service.Models.Api;
using MorphDB.Tests.Fixtures;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// A table declared with the same column twice is refused as a name that is taken — the answer adding a column
/// that already exists gets — before any statement runs. It used to reach PostgreSQL, whose own error came back
/// with the column's physical name in it. Names that differ only by case are one name, as they are when a column
/// is added.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class CreateTableDuplicateColumnContractTests
{
    private readonly HttpClient _client;

    public CreateTableDuplicateColumnContractTests(ApiIntegrationFixture fixture) => _client = fixture.Api.Client;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("qty", "qty")]
    [InlineData("qty", "QTY")]
    [InlineData("Qty", "qty")]
    public async Task A_table_declared_with_a_column_twice_is_refused_as_adding_that_column_again_is(string first, string second)
    {
        var table = $"dupcol_{Guid.NewGuid():N}"[..30];

        var created = await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns =
            [
                new CreateColumnApiRequest { Name = first, Type = "integer", Nullable = true },
                new CreateColumnApiRequest { Name = "note", Type = "text", Nullable = true },
                new CreateColumnApiRequest { Name = second, Type = "integer", Nullable = true },
            ],
        }, Ct);
        var said = await created.Content.ReadAsStringAsync(Ct);

        created.StatusCode.Should().Be(HttpStatusCode.Conflict, said);
        said.Should().Contain($"'{second}'").And.NotContain("col_");
        (await _client.GetAsync($"/api/schema/tables/{table}", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound, "nothing was created");

        // The same name, added to a table that has it.
        (await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns = [new CreateColumnApiRequest { Name = first, Type = "integer", Nullable = true }],
        }, Ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        var added = await _client.PostAsJsonAsync($"/api/schema/tables/{table}/columns",
            new CreateColumnApiRequest { Name = second, Type = "integer", Nullable = true }, Ct);
        added.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var atCreate = JsonElement.Parse(said);
        var atAdd = JsonElement.Parse(await added.Content.ReadAsStringAsync(Ct));
        foreach (var property in new[] { "error", "code", "message" })
        {
            atCreate.GetProperty(property).GetString().Should().Be(atAdd.GetProperty(property).GetString(), property);
        }
    }
}
