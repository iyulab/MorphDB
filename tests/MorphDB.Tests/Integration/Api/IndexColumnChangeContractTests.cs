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
/// The indexes a table lists are the ones it has, over the columns it has: a renamed column is listed by its new name,
/// and an index that goes with a deleted column — over it, or with a predicate that reads it — is not listed any more.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class IndexColumnChangeContractTests
{
    private readonly ApiIntegrationFixture _fixture;
    private readonly HttpClient _client;

    public IndexColumnChangeContractTests(ApiIntegrationFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Api.Client;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_index_follows_a_renamed_column(bool throughTheSchemaManager)
    {
        var table = await CreateTableAsync();
        await CreateIndexAsync(table, "by_both", ["note", "status"], "status = 'status'");

        using var scope = _fixture.Api.Services.CreateScope();
        var schema = scope.ServiceProvider.GetRequiredService<ISchemaManager>();
        var before = (await schema.GetTableAsync(_fixture.Api.ProjectId, table, Ct))!;
        if (throughTheSchemaManager)
        {
            await schema.RenameColumnAsync(new RenameColumnRequest
            {
                ColumnId = before.Columns.Single(c => c.LogicalName == "status").ColumnId,
                NewLogicalName = "state",
                ExpectedVersion = before.SchemaVersion,
            }, Ct);
        }
        else
        {
            var renamed = await _client.PatchAsJsonAsync(
                $"/api/schema/tables/{table}/columns/status", new UpdateColumnApiRequest { Name = "state", Version = before.SchemaVersion }, Ct);
            renamed.StatusCode.Should().Be(HttpStatusCode.OK, await renamed.Content.ReadAsStringAsync(Ct));
        }

        (await ListedAsync(table)).Should().Equal("by_both(note,state)");

        var after = (await schema.GetTableAsync(_fixture.Api.ProjectId, table, Ct))!;
        var index = after.Indexes.Single();
        index.WhereClause.Should().Be("state = 'status'", "the literal is a value, not the column");
        index.Columns.Select(c => c.PhysicalName).Should().Equal(
            after.Columns.Single(c => c.LogicalName == "note").PhysicalName,
            after.Columns.Single(c => c.LogicalName == "state").PhysicalName);
    }

    [Fact]
    public async Task An_index_that_goes_with_a_deleted_column_is_not_listed_and_its_name_is_free()
    {
        var table = await CreateTableAsync();
        await CreateIndexAsync(table, "over_it", ["status"]);
        await CreateIndexAsync(table, "over_both", ["note", "status"]);
        await CreateIndexAsync(table, "reads_it", ["note"], "status = 'open'");
        await CreateIndexAsync(table, "without_it", ["note"]);

        (await _client.DeleteAsync($"/api/schema/tables/{table}/columns/status", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await ListedAsync(table)).Should().Equal("without_it(note)");
        await CreateIndexAsync(table, "reads_it", ["note"]);
    }

    private async Task<string> CreateTableAsync()
    {
        var table = $"ixc_{Guid.NewGuid():N}"[..24];
        (await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns =
            [
                new CreateColumnApiRequest { Name = "status", Type = "text", Nullable = true },
                new CreateColumnApiRequest { Name = "note", Type = "text", Nullable = true },
            ],
        }, Ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        return table;
    }

    private async Task CreateIndexAsync(string table, string name, string[] columns, string? where = null)
    {
        var created = await _client.PostAsJsonAsync(
            $"/api/schema/tables/{table}/indexes", new CreateIndexApiRequest { Name = name, Columns = columns, Where = where }, Ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
    }

    private async Task<List<string>> ListedAsync(string table)
    {
        var current = await _client.GetFromJsonAsync<JsonElement>($"/api/schema/tables/{table}", Ct);
        return [.. current.GetProperty("indexes").EnumerateArray().Select(i =>
            $"{i.GetProperty("name").GetString()}({string.Join(',', i.GetProperty("columns").EnumerateArray().Select(c => c.GetString()))})")];
    }
}
