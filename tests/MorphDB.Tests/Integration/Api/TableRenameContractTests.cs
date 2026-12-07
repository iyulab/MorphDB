using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MorphDB.Core.Abstractions;
using MorphDB.Core.Models;
using MorphDB.Tests.Fixtures;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// A lookup, a rollup and a view name the tables they read. A table given another name is still the table they read: what
/// they answer does not change, and a view can still be changed. A table a view reads is not deleted under it, and the
/// refusal says what is in the way.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class TableRenameContractTests
{
    private readonly ApiIntegrationFixture _fixture;
    private readonly HttpClient _client;

    public TableRenameContractTests(ApiIntegrationFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Api.Client;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("fail", "fail", false)]
    [InlineData("fail", "fail", true)]
    [InlineData("null", "empty", false)]
    public async Task A_lookup_and_a_rollup_read_the_same_after_their_tables_are_renamed(string lookupMissing, string rollupMissing, bool throughTheLibrary)
    {
        var (parents, children) = await CreatePairAsync(lookupMissing, rollupMissing);
        (await ReadAsync(children, "grade_of")).Should().Equal("A", "A");
        (await ReadAsync(parents, "total")).Should().Equal("7");

        var (parentsNow, childrenNow) = (Name("the parents"), Name("자식"));
        await RenamedAsync(parents, parentsNow, throughTheLibrary);
        await RenamedAsync(children, childrenNow, throughTheLibrary);

        (await ReadAsync(childrenNow, "grade_of")).Should().Equal("A", "A");
        (await ReadAsync(parentsNow, "total")).Should().Equal("7");

        // A column of the target is still followed, so the lookup is found under the target's new name.
        (await RenameColumnAsync(parentsNow, "grade", "rank")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadAsync(childrenNow, "grade_of")).Should().Equal("A", "A");
    }

    [Fact]
    public async Task A_lookup_into_its_own_table_follows_the_table()
    {
        var table = await CreateTableAsync(new { name = "code", type = "text" }, new { name = "boss", type = "text", nullable = true });
        await AddColumnAsync(table, new { name = "boss_of_boss", type = "text", lookup = new { relationColumn = "boss", targetTable = table, targetColumn = "boss", matchColumn = "code", whenTargetMissing = "null" } });
        await InsertAsync(table, new { code = "a", boss = "top" });
        await InsertAsync(table, new { code = "b", boss = "a" });
        (await ReadAsync(table, "boss_of_boss")).Should().BeEquivalentTo("", "top");

        var now = Name("staff");
        await RenamedAsync(table, now);

        (await ReadAsync(now, "boss_of_boss")).Should().BeEquivalentTo("", "top");
    }

    [Fact]
    public async Task A_table_made_under_the_name_let_go_is_not_the_one_a_lookup_reads()
    {
        var (parents, children) = await CreatePairAsync("null", "empty");
        await RenamedAsync(parents, parents + "_old");
        (await PostAsync("/api/schema/tables", new { name = parents, columns = new[] { new { name = "code", type = "text" }, new { name = "grade", type = "text" } } }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        await InsertAsync(parents, new { code = "k", grade = "Z" });

        (await ReadAsync(children, "grade_of")).Should().Equal("A", "A");
    }

    [Theory]
    [InlineData("orders", "lines")]
    [InlineData("open orders", "order lines")]   // written quoted inside an expression
    [InlineData("주문", "명세")]
    public async Task A_view_follows_the_tables_it_reads(string ordersTo, string linesTo)
    {
        var orders = await CreateTableAsync(new { name = "note", type = "text" }, new { name = "price", type = "integer" });
        var lines = await CreateTableAsync(new { name = "note", type = "text" }, new { name = "price", type = "integer" });
        await InsertAsync(orders, new { note = "k", price = 1 });
        await InsertAsync(orders, new { note = "z", price = 100 });
        await InsertAsync(lines, new { note = "k", price = 7 });
        await InsertAsync(lines, new { note = "z", price = 1 });
        var view = Name("vw");
        var created = await PostAsync("/api/views", new
        {
            name = view,
            baseTable = orders,
            joins = new[] { new { table = lines, joinType = "inner", condition = $"{orders}.note = \"{lines}\".note" } },
            columns = new object[]
            {
                new { source = "note", alias = "note" },
                new { source = $"{lines}.price", alias = "line" },
                new { expression = $"CASE WHEN {orders}.note = '{orders}.note' THEN 0 ELSE price + {lines}.price END", alias = "sum", dataType = "integer" },
            },
            filters = new[] { new { field = $"{lines}.price", @operator = "gt", value = 2 } },
            orderBy = new[] { new { column = $"{orders}.price" } },
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        (await ReadViewAsync(view, "note", "line", "sum")).Should().Equal("k:7:8");

        var (ordersNow, linesNow) = (Name(ordersTo), Name(linesTo));
        await RenamedAsync(orders, ordersNow);
        await RenamedAsync(lines, linesNow);

        await PatchViewAsync(view, new { limit = 10 });
        (await ReadViewAsync(view, "note", "line", "sum")).Should().Equal("k:7:8");

        // The expression the view lists is the one it now has, with the literal that reads like the old name left alone.
        var sum = (await _client.GetFromJsonAsync<JsonElement>($"/api/views/{view}", Ct)).GetProperty("columns").EnumerateArray()
            .Single(c => c.GetProperty("name").GetString() == "sum").GetProperty("expression").GetString();
        sum.Should().Contain(linesNow).And.NotContain(lines).And.Contain($"'{orders}.note'");

        // A column of a renamed table is still followed.
        (await RenameColumnAsync(linesNow, "price", "amount")).StatusCode.Should().Be(HttpStatusCode.OK);
        await PatchViewAsync(view, new { limit = 11 });
        (await ReadViewAsync(view, "note", "line", "sum")).Should().Equal("k:7:8");
    }

    [Fact]
    public async Task A_name_a_view_cannot_take_for_its_table_is_refused()
    {
        var table = await CreateTableAsync(new { name = "note", type = "text" });
        var other = await CreateTableAsync(new { name = "note", type = "text" });
        var (plain, qualified, alias) = (Name("vw"), Name("vw"), Name("o"));
        (await PostAsync("/api/views", new { name = plain, baseTable = table, columns = new[] { new { source = "note", alias = "note" } } }))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        // Nothing is written before a dot, so a name with one can stand.
        var dotted = Name("sales.eu");
        await RenamedAsync(table, dotted);
        await PatchViewAsync(plain, new { limit = 10 });
        await RenamedAsync(dotted, table);

        var created = await PostAsync("/api/views", new
        {
            name = qualified,
            baseTable = table,
            joins = new[] { new { table = other, alias, joinType = "inner", condition = $"{table}.note = {other}.note" } },
            columns = new object[] { new { source = $"{table}.note", alias = "note" }, new { source = $"{alias}._id", alias = "other_id" } },
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));

        await ShouldBeRefusedAsync(await RenameAsync(table, dotted), "TABLE_USED_BY_VIEW", qualified);
        await ShouldBeRefusedAsync(await RenameAsync(table, alias), "TABLE_USED_BY_VIEW", qualified);

        await PatchViewAsync(qualified, new { limit = 10 });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_delete_names_the_views_and_the_relations_in_the_way(bool renamedFirst)
    {
        var target = await CreateTableAsync(new { name = "code", type = "text", unique = true });
        var source = await CreateTableAsync(new { name = "target_code", type = "text", nullable = true });
        var (view, relation) = (Name("vw"), Name("rel"));
        (await PostAsync("/api/views", new { name = view, baseTable = target, columns = new[] { new { source = "code", alias = "code" } } }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        if (renamedFirst)
        {
            var now = Name("targets");
            await RenamedAsync(target, now);
            target = now;
        }

        var refused = await DeleteTableAsync(target);
        (await refused.Content.ReadAsStringAsync(Ct)).Should().NotContain("relation");
        await ShouldBeRefusedAsync(refused, "TABLE_HAS_DEPENDENTS", view);

        var created = await PostAsync("/api/schema/relations", new { name = relation, sourceTable = source, sourceColumn = "target_code", targetTable = target, targetColumn = "code", enforceOnWrite = true });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        await ShouldBeRefusedAsync(await DeleteTableAsync(target), "TABLE_HAS_DEPENDENTS", view, relation);

        (await _client.DeleteAsync($"/api/views/{view}", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var byRelation = await DeleteTableAsync(target);
        (await byRelation.Content.ReadAsStringAsync(Ct)).Should().NotContain("view");
        await ShouldBeRefusedAsync(byRelation, "TABLE_HAS_DEPENDENTS", relation, source);

        (await DeleteTableAsync(source)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await DeleteTableAsync(target)).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    /// <summary>
    /// A lookup is stored while nothing can rename its target: one stored between a rename reading the lookups and
    /// committing would keep the name the table had.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_lookup_is_declared_under_the_lock_a_rename_of_its_target_takes(bool withItsTable)
    {
        var target = await CreateTableAsync(new { name = "code", type = "text" }, new { name = "grade", type = "text" });
        var source = await CreateTableAsync(new { name = "target_code", type = "text" });
        var lookup = new { name = "grade_of", type = "text", lookup = new { relationColumn = "target_code", targetTable = target, targetColumn = "grade", matchColumn = "code" } };
        var id = (await TableAsync(target)).GetProperty("id").GetString();

        Task<HttpResponseMessage> declared;
        await using (await _fixture.Api.Services.GetRequiredService<IAdvisoryLockManager>().AcquireDdlLockAsync($"table:{id}", TimeSpan.FromSeconds(5), Ct))
        {
            declared = withItsTable
                ? PostAsync("/api/schema/tables", new { name = Name("drv"), columns = new object[] { new { name = "target_code", type = "text" }, lookup } })
                : PostAsync($"/api/schema/tables/{source}/columns", lookup);
            (await Task.WhenAny(declared, Task.Delay(TimeSpan.FromSeconds(2), Ct))).Should().NotBe(declared, "the target is locked");
        }

        var response = await declared;
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>A job is for the table it was requested for, whatever that is called, and whatever has its old name, when it runs.</summary>
    [Fact]
    public async Task A_job_requested_before_a_rename_is_carried_out_on_the_same_table()
    {
        var table = await CreateTableAsync(new { name = "note", type = "text" });
        await InsertAsync(table, new { note = "first" });
        using var scope = _fixture.Api.Services.CreateScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IBulkOperationService>();
        var executor = scope.ServiceProvider.GetRequiredService<IBulkJobExecutor>();
        using var csv = new MemoryStream("note\nimported\n"u8.ToArray());
        var import = await jobs.StartCsvImportAsync(_fixture.Api.ProjectId, table, csv, new CsvImportOptions(), Ct);
        var export = await jobs.StartCsvExportAsync(_fixture.Api.ProjectId, table, new CsvExportOptions(), Ct);

        var now = Name("notes");
        await RenamedAsync(table, now);
        (await PostAsync("/api/schema/tables", new { name = table, columns = new[] { new { name = "note", type = "text" } } })).StatusCode.Should().Be(HttpStatusCode.Created);

        await foreach (var row in executor.ProcessImportAsync(import.JobId, Ct))
            row.Success.Should().BeTrue();
        using var file = new MemoryStream();
        await executor.StreamExportAsync(export.JobId, file, Ct);

        (await ReadAsync(now, "note")).Should().BeEquivalentTo("first", "imported");
        (await ReadAsync(table, "note")).Should().BeEmpty();
        System.Text.Encoding.UTF8.GetString(file.ToArray()).Should().Contain("first");
    }

    private static string Name(string prefix) => $"{prefix}_{Guid.NewGuid():N}"[..(prefix.Length + 12)];

    private static async Task ShouldBeRefusedAsync(HttpResponseMessage response, string code, params string[] names)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        var error = JsonElement.Parse(text);
        error.GetProperty("code").GetString().Should().Be(code);
        foreach (var name in names)
            error.GetProperty("message").GetString().Should().Contain($"'{name}'");
        PhysicalNameGuard.FindPhysicalNames(text).Should().BeEmpty("the refusal must not carry a physical name");
    }

    /// <summary>A parent graded A and two children: each child looks its parent's grade up by code, and a parent sums its children.</summary>
    private async Task<(string Parents, string Children)> CreatePairAsync(string lookupMissing, string rollupMissing)
    {
        var parents = await CreateTableAsync(new { name = "code", type = "text" }, new { name = "grade", type = "text" });
        var children = await CreateTableAsync(new { name = "parent_code", type = "text" }, new { name = "parent", type = "uuid" }, new { name = "amount", type = "integer" });
        await AddColumnAsync(children, new
        {
            name = "grade_of",
            type = "text",
            lookup = new { relationColumn = "parent_code", targetTable = parents, targetColumn = "grade", matchColumn = "code", whenTargetMissing = lookupMissing },
        });
        await AddColumnAsync(parents, new
        {
            name = "total",
            type = "integer",
            rollup = new { relation = "children", targetTable = children, foreignKeyColumn = "parent", sourceColumn = "amount", aggregation = "sum", whenTargetMissing = rollupMissing },
        });

        var parent = await InsertAsync(parents, new { code = "k", grade = "A" });
        foreach (var amount in (int[])[5, 2])
            await InsertAsync(children, new { parent_code = "k", parent, amount });
        return (parents, children);
    }

    private async Task<string> CreateTableAsync(params object[] columns)
    {
        var table = Name("tbr");
        var response = await PostAsync("/api/schema/tables", new { name = table, columns });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return table;
    }

    private async Task AddColumnAsync(string table, object column)
    {
        var added = await PostAsync($"/api/schema/tables/{table}/columns", column);
        added.StatusCode.Should().Be(HttpStatusCode.Created, await added.Content.ReadAsStringAsync(Ct));
    }

    private async Task<string> InsertAsync(string table, object row)
    {
        var created = await PostAsync($"/api/data/{Uri.EscapeDataString(table)}", row);
        var text = await created.Content.ReadAsStringAsync(Ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created, text);
        return JsonElement.Parse(text).GetProperty("id").GetString()!;
    }

    private Task<HttpResponseMessage> PostAsync(string path, object body) => _client.PostAsJsonAsync(path, body, Ct);

    private Task<JsonElement> TableAsync(string table) =>
        _client.GetFromJsonAsync<JsonElement>($"/api/schema/tables/{Uri.EscapeDataString(table)}", Ct);

    private Task<HttpResponseMessage> DeleteTableAsync(string table) =>
        _client.DeleteAsync($"/api/schema/tables/{Uri.EscapeDataString(table)}", Ct);

    private async Task<HttpResponseMessage> RenameAsync(string table, string to) =>
        await _client.PatchAsJsonAsync(
            $"/api/schema/tables/{Uri.EscapeDataString(table)}", new { name = to, version = (await TableAsync(table)).GetProperty("version").GetInt32() }, Ct);

    private async Task RenamedAsync(string table, string to, bool throughTheLibrary = false)
    {
        if (!throughTheLibrary)
        {
            var renamed = await RenameAsync(table, to);
            renamed.StatusCode.Should().Be(HttpStatusCode.OK, await renamed.Content.ReadAsStringAsync(Ct));
            return;
        }

        using var scope = _fixture.Api.Services.CreateScope();
        var schema = scope.ServiceProvider.GetRequiredService<ISchemaManager>();
        var metadata = (await schema.GetTableAsync(_fixture.Api.ProjectId, table, Ct))!;
        (await schema.UpdateTableAsync(new UpdateTableRequest { TableId = metadata.TableId, LogicalName = to, ExpectedVersion = metadata.SchemaVersion }, Ct))
            .LogicalName.Should().Be(to);
    }

    private async Task<HttpResponseMessage> RenameColumnAsync(string table, string from, string to) =>
        await _client.PatchAsJsonAsync(
            $"/api/schema/tables/{Uri.EscapeDataString(table)}/columns/{from}", new { name = to, version = (await TableAsync(table)).GetProperty("version").GetInt32() }, Ct);

    private async Task PatchViewAsync(string view, object change)
    {
        var response = await _client.PatchAsJsonAsync($"/api/views/{view}", change, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    private Task<List<string>> ReadAsync(string table, params string[] columns) => RowsAsync($"/api/data/{Uri.EscapeDataString(table)}", columns);

    private Task<List<string>> ReadViewAsync(string view, params string[] columns) => RowsAsync($"/api/views/{view}/data", columns);

    private async Task<List<string>> RowsAsync(string path, string[] columns)
    {
        var response = await _client.GetAsync(path, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return [.. JsonElement.Parse(text).GetProperty("data").EnumerateArray()
            .Select(r => r.TryGetProperty("data", out var data) ? data : r)
            .Select(r => string.Join(':', columns.Select(c => r.GetProperty(c).ToString())))];
    }
}
