using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using MorphDB.Core.Abstractions;
using MorphDB.Tests.Fixtures;
using Npgsql;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// A lookup, a rollup and a relation name columns of two tables. A rename on either side leaves them reading what they
/// read; a column they need is not deleted under them; and a relation goes with the column it is declared on. A name a
/// rename has let go is free for another.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class DerivedColumnChangeContractTests
{
    private readonly ApiIntegrationFixture _fixture;
    private readonly HttpClient _client;

    public DerivedColumnChangeContractTests(ApiIntegrationFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Api.Client;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("fail", "fail")]
    [InlineData("null", "empty")]
    public async Task A_lookup_and_a_rollup_read_the_same_after_every_column_they_name_is_renamed(string lookupMissing, string rollupMissing)
    {
        var (parents, children) = await CreatePairAsync(lookupMissing, rollupMissing);
        (await ReadAsync(children, "grade_of")).Should().Equal("A", "A", "A");
        (await ReadAsync(parents, "total", "listed")).Should().Equal("7:5, 2");

        foreach (var (table, from, to) in ((string, string, string)[])
                 [
                     (parents, "code", "key"), (parents, "grade", "rank class"), (parents, "seq", "revision"),
                     (children, "parent_code", "parent_key"), (children, "parent", "owner"), (children, "amount", "qty"), (children, "kind", "sort"), (children, "label", "tag line"),
                 ])
        {
            var renamed = await RenameAsync(table, from, to);
            renamed.StatusCode.Should().Be(HttpStatusCode.OK, await renamed.Content.ReadAsStringAsync(Ct));
        }

        (await ReadAsync(children, "grade_of")).Should().Equal("A", "A", "A");
        (await ReadAsync(parents, "total", "listed")).Should().Equal("7:5, 2");
    }

    [Fact]
    public async Task A_name_an_order_cannot_write_is_refused()
    {
        var (parents, children) = await CreatePairAsync("fail", "fail");

        await ShouldBeRefusedAsync(await RenameAsync(parents, "seq", "seq no"), "COLUMN_USED_BY_LOOKUP", "grade_of");
        await ShouldBeRefusedAsync(await RenameAsync(children, "amount", "a,b"), "COLUMN_USED_BY_ROLLUP", "listed");
    }

    [Fact]
    public async Task A_column_a_lookup_or_a_rollup_needs_is_not_deleted()
    {
        var (parents, children) = await CreatePairAsync("fail", "fail");

        foreach (var column in (string[])["code", "grade", "seq"])
            await ShouldBeRefusedAsync(await DeleteColumnAsync(parents, column), "COLUMN_USED_BY_LOOKUP", "grade_of");
        await ShouldBeRefusedAsync(await DeleteColumnAsync(children, "parent_code"), "COLUMN_USED_BY_LOOKUP", "grade_of");
        foreach (var column in (string[])["parent", "amount", "kind"])
            await ShouldBeRefusedAsync(await DeleteColumnAsync(children, column), "COLUMN_USED_BY_ROLLUP", "total");

        (await DeleteColumnAsync(children, "grade_of")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await DeleteColumnAsync(parents, "grade")).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_target_declared_to_be_missing_at_times_loses_its_columns_freely_and_the_own_column_does_not()
    {
        var (parents, children) = await CreatePairAsync("null", "empty");

        (await DeleteColumnAsync(parents, "grade")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await DeleteColumnAsync(children, "amount")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await ShouldBeRefusedAsync(await DeleteColumnAsync(children, "parent_code"), "COLUMN_USED_BY_LOOKUP", "grade_of");

        (await ReadAsync(children, "grade_of")).Should().Equal("", "", "");
        (await ReadAsync(parents, "total")).Should().Equal("");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_relation_holds_the_column_it_points_at_and_goes_with_the_one_it_is_declared_on(bool enforced)
    {
        var target = await CreateTableAsync(new { name = "code", type = "text", unique = true });
        var source = await CreateTableAsync(new { name = "target_code", type = "text", nullable = true }, new { name = "note", type = "text", nullable = true });
        var relation = Name("rel");
        var created = await PostAsync("/api/schema/relations", new
        {
            name = relation,
            sourceTable = source,
            sourceColumn = "target_code",
            targetTable = target,
            targetColumn = "code",
            enforceOnWrite = enforced,
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));

        await ShouldBeRefusedAsync(await DeleteColumnAsync(target, "code"), "COLUMN_USED_BY_RELATION", relation);

        (await DeleteColumnAsync(source, "target_code")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await TableAsync(source)).GetProperty("relations").GetArrayLength().Should().Be(0);
        (await DeleteColumnAsync(target, "code")).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    /// <summary>
    /// What keeps a column unique and what holds a relation go when they are turned off, after a rename through the library
    /// and where an earlier version renamed the physical columns and left the constraints named after the old ones.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_relation_and_a_unique_column_let_go_of_their_constraints_after_a_rename(bool physicallyRenamedBefore)
    {
        var target = await CreateTableAsync(new { name = "code", type = "text", unique = true });
        var source = await CreateTableAsync(new { name = "target_code", type = "text", nullable = true });
        async Task<string> RelateAsync(string column, bool enforced)
        {
            var created = await PostAsync("/api/schema/relations", new
            {
                name = Name("rel"),
                sourceTable = source,
                sourceColumn = "target_code",
                targetTable = target,
                targetColumn = column,
                enforceOnWrite = enforced,
            });
            created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
            return JsonElement.Parse(await created.Content.ReadAsStringAsync(Ct)).GetProperty("id").GetString()!;
        }

        var relation = await RelateAsync("code", enforced: true);
        var loose = await RelateAsync("_id", enforced: false);
        await RenameThroughLibraryAsync(target, "code", "key");
        await RenameThroughLibraryAsync(source, "target_code", "target_key");
        if (physicallyRenamedBefore)
        {
            await RenamePhysicallyAsync(target, "key");
            await RenamePhysicallyAsync(source, "target_key");
        }

        var refused = await SetUniqueOffAsync(target, "key");
        var text = await refused.Content.ReadAsStringAsync(Ct);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        JsonElement.Parse(text).GetProperty("code").GetString().Should().Be("COLUMN_USED_BY_RELATION");
        PhysicalNameGuard.FindPhysicalNames(text).Should().BeEmpty("the refusal must not carry a physical name");

        // The other relation of the column has no foreign key, and takes none with it.
        (await ForeignKeysAsync(source)).Should().Be(1);
        (await _client.DeleteAsync($"/api/schema/relations/{loose}", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ForeignKeysAsync(source)).Should().Be(1);

        (await _client.DeleteAsync($"/api/schema/relations/{relation}", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await PostAsync($"/api/data/{source}", new { target_key = "nowhere" })).StatusCode.Should().Be(HttpStatusCode.Created);

        (await SetUniqueOffAsync(target, "key")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PostAsync($"/api/data/{target}", new { key = "twice" })).StatusCode.Should().Be(HttpStatusCode.Created);
        (await PostAsync($"/api/data/{target}", new { key = "twice" })).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task A_name_a_rename_has_let_go_is_free_for_another_column()
    {
        var table = await CreateTableAsync(new { name = "a", type = "text", nullable = true, unique = true });
        (await PostAsync($"/api/schema/tables/{table}/columns", new { name = "f", type = "text", formula = new { formula = "a" } })).StatusCode.Should().Be(HttpStatusCode.Created);
        (await RenameAsync(table, "f", "g")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PostAsync($"/api/schema/tables/{table}/columns", new { name = "f", type = "text", formula = new { formula = "a" } })).StatusCode.Should().Be(HttpStatusCode.Created);
        (await PostAsync($"/api/data/{table}", new { a = "first" })).StatusCode.Should().Be(HttpStatusCode.Created);

        foreach (var to in (string[])["b", "c"])
        {
            (await RenameAsync(table, "a", to)).StatusCode.Should().Be(HttpStatusCode.OK);
            var added = await PostAsync($"/api/schema/tables/{table}/columns", new { name = "a", type = "text", nullable = true, unique = true });
            added.StatusCode.Should().Be(HttpStatusCode.Created, await added.Content.ReadAsStringAsync(Ct));
        }

        (await PostAsync($"/api/data/{table}", new { a = "1", b = "2", c = "3" })).StatusCode.Should().Be(HttpStatusCode.Created);
        (await ReadAsync(table, "a", "b", "c")).Should().BeEquivalentTo(":first:", "1:2:3");
    }

    [Fact]
    public async Task A_name_a_view_has_let_go_is_free_for_another()
    {
        var table = await CreateTableAsync(new { name = "a", type = "text" });
        var view = Name("vw");
        (await PostAsync("/api/views", new { name = view, baseTable = table })).StatusCode.Should().Be(HttpStatusCode.Created);
        (await _client.PatchAsJsonAsync($"/api/views/{view}", new { name = view + "_old" }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        var again = await PostAsync("/api/views", new { name = view, baseTable = table });
        again.StatusCode.Should().Be(HttpStatusCode.Created, await again.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_name_a_table_has_let_go_is_free_for_another()
    {
        var table = await CreateTableAsync(new { name = "a", type = "text" });
        (await PostAsync($"/api/data/{table}", new { a = "first" })).StatusCode.Should().Be(HttpStatusCode.Created);
        var version = (await TableAsync(table)).GetProperty("version").GetInt32();
        (await _client.PatchAsJsonAsync($"/api/schema/tables/{table}", new { name = table + "_old", version }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        var recreated = await PostAsync("/api/schema/tables", new { name = table, columns = new[] { new { name = "a", type = "integer" } } });
        recreated.StatusCode.Should().Be(HttpStatusCode.Created, await recreated.Content.ReadAsStringAsync(Ct));
        (await ReadAsync(table, "a")).Should().BeEmpty();
        (await ReadAsync(table + "_old", "a")).Should().Equal("first");
    }

    private static string Name(string prefix) => $"{prefix}_{Guid.NewGuid():N}"[..20];

    private static async Task ShouldBeRefusedAsync(HttpResponseMessage response, string code, string names)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        var error = JsonElement.Parse(text);
        error.GetProperty("code").GetString().Should().Be(code);
        error.GetProperty("message").GetString().Should().Contain($"'{names}'");
        PhysicalNameGuard.FindPhysicalNames(text).Should().BeEmpty("the refusal must not carry a physical name");
    }

    /// <summary>A parent graded A and three children: each child looks its parent's grade up by code, and a parent sums and lists two of its children.</summary>
    private async Task<(string Parents, string Children)> CreatePairAsync(string lookupMissing, string rollupMissing)
    {
        var parents = await CreateTableAsync(
            new { name = "code", type = "text" }, new { name = "grade", type = "text" }, new { name = "seq", type = "integer" });
        var children = await CreateTableAsync(
            new { name = "parent_code", type = "text" }, new { name = "parent", type = "uuid" }, new { name = "amount", type = "integer" }, new { name = "kind", type = "text" }, new { name = "label", type = "text" });

        async Task AddAsync(string table, object column)
        {
            var added = await PostAsync($"/api/schema/tables/{table}/columns", column);
            added.StatusCode.Should().Be(HttpStatusCode.Created, await added.Content.ReadAsStringAsync(Ct));
        }

        await AddAsync(children, new
        {
            name = "grade_of",
            type = "text",
            lookup = new { relationColumn = "parent_code", targetTable = parents, targetColumn = "grade", matchColumn = "code", orderBy = "seq desc, _id", whenTargetMissing = lookupMissing },
        });
        var filter = new { field = "kind", @operator = "eq", value = "counted" };
        await AddAsync(parents, new
        {
            name = "total",
            type = "integer",
            rollup = new { relation = "children", targetTable = children, foreignKeyColumn = "parent", sourceColumn = "amount", aggregation = "sum", filter, whenTargetMissing = rollupMissing },
        });
        await AddAsync(parents, new
        {
            name = "listed",
            type = "text",
            rollup = new { relation = "children", targetTable = children, foreignKeyColumn = "parent", sourceColumn = "label", aggregation = "stringConcat", filter, orderBy = "amount desc", whenTargetMissing = rollupMissing },
        });

        var created = await PostAsync($"/api/data/{parents}", new { code = "k", grade = "A", seq = 2 });
        var id = JsonElement.Parse(await created.Content.ReadAsStringAsync(Ct)).GetProperty("id").GetString();
        foreach (var (amount, kind) in ((int, string)[])[(5, "counted"), (2, "counted"), (9, "not")])
            (await PostAsync($"/api/data/{children}", new { parent_code = "k", parent = id, amount, kind, label = $"{amount}" })).StatusCode.Should().Be(HttpStatusCode.Created);
        return (parents, children);
    }

    private async Task<string> CreateTableAsync(params object[] columns)
    {
        var table = Name("drv");
        var response = await PostAsync("/api/schema/tables", new { name = table, columns });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return table;
    }

    private Task<HttpResponseMessage> PostAsync(string path, object body) => _client.PostAsJsonAsync(path, body, Ct);

    private Task<JsonElement> TableAsync(string table) => _client.GetFromJsonAsync<JsonElement>($"/api/schema/tables/{table}", Ct);

    private async Task<HttpResponseMessage> RenameAsync(string table, string from, string to) =>
        await _client.PatchAsJsonAsync(
            $"/api/schema/tables/{table}/columns/{from}", new { name = to, version = (await TableAsync(table)).GetProperty("version").GetInt32() }, Ct);

    private async Task<HttpResponseMessage> SetUniqueOffAsync(string table, string column) =>
        await _client.PatchAsJsonAsync(
            $"/api/schema/tables/{table}/columns/{column}", new { unique = false, version = (await TableAsync(table)).GetProperty("version").GetInt32() }, Ct);

    private async Task RenameThroughLibraryAsync(string table, string from, string to)
    {
        using var scope = _fixture.Api.Services.CreateScope();
        var schema = scope.ServiceProvider.GetRequiredService<ISchemaManager>();
        var metadata = (await schema.GetTableAsync(_fixture.Api.ProjectId, table, Ct))!;
        await schema.RenameColumnAsync(new RenameColumnRequest
        {
            ColumnId = metadata.Columns.Single(c => c.LogicalName == from).ColumnId,
            NewLogicalName = to,
            ExpectedVersion = metadata.SchemaVersion,
        }, Ct);
    }

    /// <summary>Gives a column another physical name and leaves its constraints named after the one it had.</summary>
    private async Task RenamePhysicallyAsync(string table, string column)
    {
        await using var connection = new NpgsqlConnection(_fixture.Postgres.ConnectionString);
        var (id, tablePhysical, physical) = await connection.QuerySingleAsync<(Guid, string, string)>(
            """
            SELECT c.column_id, t.physical_name, c.physical_name
            FROM morphdb._morph_columns c INNER JOIN morphdb._morph_tables t USING (table_id)
            WHERE t.logical_name = @table AND c.logical_name = @column AND c.is_active
            """,
            new { table, column });
        var renamed = $"col_{Guid.NewGuid():N}"[..16];
        await connection.ExecuteAsync($"ALTER TABLE \"{tablePhysical}\" RENAME COLUMN \"{physical}\" TO \"{renamed}\"");
        await connection.ExecuteAsync("UPDATE morphdb._morph_columns SET physical_name = @renamed WHERE column_id = @id", new { renamed, id });

        // The service holds the definitions it has read; a change through it makes it read them again.
        (await PostAsync($"/api/schema/tables/{table}/columns", new { name = Name("c"), type = "text", nullable = true })).EnsureSuccessStatusCode();
    }

    private async Task<int> ForeignKeysAsync(string table)
    {
        await using var connection = new NpgsqlConnection(_fixture.Postgres.ConnectionString);
        return await connection.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM pg_constraint WHERE contype = 'f' AND conrelid = (SELECT to_regclass(physical_name) FROM morphdb._morph_tables WHERE logical_name = @table AND is_active)",
            new { table });
    }

    private Task<HttpResponseMessage> DeleteColumnAsync(string table, string column) =>
        _client.DeleteAsync($"/api/schema/tables/{table}/columns/{column}", Ct);

    private async Task<List<string>> ReadAsync(string table, params string[] columns)
    {
        var response = await _client.GetAsync($"/api/data/{table}", Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return [.. JsonElement.Parse(text).GetProperty("data").EnumerateArray()
            .Select(r => string.Join(':', columns.Select(c => r.GetProperty("data").GetProperty(c).ToString())))];
    }
}
