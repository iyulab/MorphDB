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
/// A view is declared in logical names and every later change of it is built from that declaration. PostgreSQL keeps the
/// view reading a renamed column, so a declaration left with the old name shows only when the view is next changed. A
/// rename follows the column wherever a view names it; a column a view reads is not deleted or retyped under it.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class ViewColumnChangeContractTests
{
    private readonly ApiIntegrationFixture _fixture;
    private readonly HttpClient _client;

    public ViewColumnChangeContractTests(ApiIntegrationFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Api.Client;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("amount", false)]
    [InlineData("amount", true)]
    [InlineData("net price", false)]   // written quoted inside an expression
    [InlineData("금액", false)]
    public async Task A_view_follows_a_renamed_column_everywhere_it_names_it(string to, bool throughTheSchemaManager)
    {
        var table = await CreateTableAsync();
        await InsertAsync(table, "a", 2);
        await InsertAsync(table, "b", 3);
        await InsertAsync(table, "price", 5);
        var view = await CreateViewAsync(new CreateViewApiRequest
        {
            Name = Name("vw"),
            BaseTable = table,
            Columns =
            [
                new ViewColumnApiSpec { Source = "note", Alias = "note" },
                new ViewColumnApiSpec { Source = "price", Alias = "price" },
                new ViewColumnApiSpec { Source = $"{table}.price", Alias = "qualified" },
                new ViewColumnApiSpec { Expression = $"CASE WHEN note = 'price' THEN 0 ELSE price + {table}.price END", Alias = "twice", DataType = "integer" },
            ],
            Filters = [new ViewFilterApiSpec { Field = "price", Operator = "gt", Value = 2 }],
            OrderBy = [new ViewOrderApiSpec { Column = "price", Descending = true }],
        });
        var before = await ReadAsync(view);
        before.Should().Equal("price:5:5:0", "b:3:3:6");

        if (throughTheSchemaManager)
            await RenameThroughManagerAsync(table, "price", to);
        else
            (await PatchColumnAsync(table, "price", name: to)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await ReadAsync(view)).Should().Equal(before);
        await PatchViewAsync(view, new { limit = 10 });
        (await ReadAsync(view)).Should().Equal(before, "the view was built again from its declaration");
    }

    [Fact]
    public async Task A_grouped_view_follows_a_renamed_column()
    {
        var table = await CreateTableAsync();
        await InsertAsync(table, "a", 2);
        await InsertAsync(table, "a", 3);
        var view = await CreateViewAsync(new CreateViewApiRequest
        {
            Name = Name("vw"),
            BaseTable = table,
            Columns =
            [
                new ViewColumnApiSpec { Source = "note", Alias = "kind" },
                new ViewColumnApiSpec { Source = "price", Alias = "total", Aggregation = "sum", DataType = "integer" },
            ],
            GroupBy = ["note"],
            OrderBy = [new ViewOrderApiSpec { Column = "total" }],
        });

        (await PatchColumnAsync(table, "note", name: "label")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PatchColumnAsync(table, "price", name: "amount")).StatusCode.Should().Be(HttpStatusCode.OK);

        await PatchViewAsync(view, new { limit = 10 });
        var row = (await RowsAsync(view)).Single();
        row.GetProperty("kind").GetString().Should().Be("a");
        row.GetProperty("total").GetInt32().Should().Be(5);

        // `total` is the sum the view orders by; as a column of the table it would be read instead of the sum.
        await ShouldBeUsedByViewAsync(await PatchColumnAsync(table, "amount", name: "total"), view);
    }

    [Fact]
    public async Task A_view_follows_a_renamed_column_of_a_table_it_joins_and_only_that_one()
    {
        var orders = await CreateTableAsync();
        var lines = await CreateTableAsync();
        await InsertAsync(orders, "k", 1);
        await InsertAsync(lines, "k", 7);
        var view = await CreateViewAsync(new CreateViewApiRequest
        {
            Name = Name("vw"),
            BaseTable = orders,
            Joins = [new ViewJoinApiSpec { Table = lines, JoinType = "inner", Condition = $"{orders}.note = {lines}.note" }],
            Columns =
            [
                new ViewColumnApiSpec { Source = "note", Alias = "note" },
                new ViewColumnApiSpec { Source = "price", Alias = "price" },
                new ViewColumnApiSpec { Source = $"{lines}.price", Alias = "qualified" },
                new ViewColumnApiSpec { Expression = $"price + {lines}.price", Alias = "twice", DataType = "integer" },
            ],
        });

        (await PatchColumnAsync(lines, "note", name: "order key")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PatchColumnAsync(lines, "price", name: "amount")).StatusCode.Should().Be(HttpStatusCode.OK);

        await PatchViewAsync(view, new { limit = 10 });
        (await ReadAsync(view)).Should().Equal("k:1:7:8");
    }

    /// <summary>A table joined twice is told apart by its aliases, wherever a view names a column, and through a rename.</summary>
    [Fact]
    public async Task A_view_reads_one_table_twice_under_two_aliases_and_follows_its_renames()
    {
        var orders = await CreateTableAsync();
        var people = await CreateTableAsync();
        await InsertAsync(orders, "buyer", 1);
        await InsertAsync(people, "buyer", 10);
        await InsertAsync(people, "payer", 11);
        ViewJoinApiSpec Join(string alias, string condition) => new() { Table = people, Alias = alias, JoinType = "inner", Condition = condition };
        var view = await CreateViewAsync(new CreateViewApiRequest
        {
            Name = Name("vw"),
            BaseTable = orders,
            Joins = [Join("buyer", "buyer.note = note"), Join("to pay", $"\"to pay\".price = buyer.price + {orders}.price")],
            Columns =
            [
                new ViewColumnApiSpec { Source = "buyer.note", Alias = "note" },
                new ViewColumnApiSpec { Source = "buyer.price", Alias = "price" },
                new ViewColumnApiSpec { Source = "to pay.note", Alias = "qualified" },
                new ViewColumnApiSpec { Expression = "buyer.price * 100 + \"to pay\".price", Alias = "twice", DataType = "integer" },
            ],
            Filters = [new ViewFilterApiSpec { Field = "to pay.price", Operator = "gt", Value = 10 }],
            OrderBy = [new ViewOrderApiSpec { Column = "to pay.price" }],
        });
        string[] read = ["buyer:10:payer:1011"];
        (await ReadAsync(view)).Should().Equal(read);
        (await ColumnsAsync(view)).Should().Contain("price:Integer:", "the type is that of the column the alias leads to");

        (await PatchColumnAsync(people, "price", name: "unit price")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PatchColumnAsync(people, "note", name: "label")).StatusCode.Should().Be(HttpStatusCode.OK);
        await PatchViewAsync(view, new { limit = 10 });
        (await ReadAsync(view)).Should().Equal(read);

        // The table takes another name; the aliases are the view's own and stay.
        (await RenameTableAsync(people, "buyer")).Should().Be(HttpStatusCode.OK, "one of its own aliases is the new name");
        await PatchViewAsync(view, new { limit = 11 });
        (await ReadAsync(view)).Should().Equal(read);
        (await RenameTableAsync("buyer", people)).Should().Be(HttpStatusCode.OK);
        (await RenameTableAsync(orders, "to pay")).Should().Be(HttpStatusCode.BadRequest, "the view already calls another table that");
        await PatchViewAsync(view, new { limit = 12 });
        (await ReadAsync(view)).Should().Equal(read);
    }

    [Fact]
    public async Task A_view_joins_its_own_base_table_under_an_alias()
    {
        var people = await CreateTableAsync();
        await InsertAsync(people, "boss", 1);
        await InsertAsync(people, "clerk", 2);
        var view = await CreateViewAsync(new CreateViewApiRequest
        {
            Name = Name("vw"),
            BaseTable = people,
            Joins = [new ViewJoinApiSpec { Table = people, Alias = "above", JoinType = "inner", Condition = $"above.price = {people}.price - 1" }],
            Columns =
            [
                new ViewColumnApiSpec { Source = "note", Alias = "note" },
                new ViewColumnApiSpec { Source = $"{people}.price", Alias = "price" },
                new ViewColumnApiSpec { Source = "above.note", Alias = "qualified" },
                new ViewColumnApiSpec { Expression = $"above.price * 10 + {people}.price", Alias = "twice", DataType = "integer" },
            ],
        });

        (await ReadAsync(view)).Should().Equal("clerk:2:boss:12");
        (await PatchColumnAsync(people, "price", name: "rank")).StatusCode.Should().Be(HttpStatusCode.OK);
        await PatchViewAsync(view, new { limit = 10 });
        (await ReadAsync(view)).Should().Equal("clerk:2:boss:12");
    }

    [Theory]
    [InlineData(null, null, "'{people}'")]
    [InlineData("a", "a", "'a'")]
    [InlineData("a", "{orders}", "'{orders}'")]
    [InlineData("base_table", "b", "'base_table'")]
    [InlineData("a", "b", "more than once")]        // the columns below are written after the table's name
    public async Task Two_tables_under_one_name_are_refused_and_the_refusal_says_which(string? first, string? second, string said)
    {
        var orders = await CreateTableAsync();
        var people = await CreateTableAsync();
        string? Fill(string? text) => text?.Replace("{orders}", orders, StringComparison.Ordinal).Replace("{people}", people, StringComparison.Ordinal);
        var response = await _client.PostAsJsonAsync("/api/views", new CreateViewApiRequest
        {
            Name = Name("vw"),
            BaseTable = orders,
            Joins =
            [
                new ViewJoinApiSpec { Table = people, Alias = Fill(first), Condition = $"{people}.price = {orders}.price" },
                new ViewJoinApiSpec { Table = people, Alias = Fill(second), Condition = $"{people}.price = {orders}.price" },
            ],
            Columns = [new ViewColumnApiSpec { Expression = $"{people}.price", Alias = "price", DataType = "integer" }],
        }, Ct);

        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        JsonElement.Parse(text).GetProperty("message").GetString().Should().Contain("joins").And.Contain(Fill(said)!);
        PhysicalNameGuard.FindPhysicalNames(text).Should().BeEmpty();
    }

    [Fact]
    public async Task A_name_a_view_cannot_take_for_the_column_is_refused()
    {
        var table = await CreateTableAsync();
        var view = await CreateViewAsync(new CreateViewApiRequest
        {
            Name = Name("vw"),
            BaseTable = table,
            Columns =
            [
                new ViewColumnApiSpec { Source = "price", Alias = "price" },
                new ViewColumnApiSpec { Expression = "upper(note)", Alias = "shout" },
            ],
        });

        await ShouldBeUsedByViewAsync(await PatchColumnAsync(table, "price", name: "net.price"), view);
        await ShouldBeUsedByViewAsync(await PatchColumnAsync(table, "price", name: "upper"), view);

        await PatchViewAsync(view, new { limit = 10 });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_column_a_view_reads_is_not_deleted_or_retyped_until_the_view_is_gone(bool materialized)
    {
        var table = await CreateTableAsync();
        var view = await CreateViewAsync(new CreateViewApiRequest
        {
            Name = Name("vw"),
            BaseTable = table,
            Materialized = materialized,
            Columns = [new ViewColumnApiSpec { Source = "price", Alias = "price" }],
        });

        await ShouldBeUsedByViewAsync(await DeleteColumnAsync(table, "price"), view);
        await ShouldBeUsedByViewAsync(await PatchColumnAsync(table, "price", type: "decimal"), view);
        (await DeleteColumnAsync(table, "note")).StatusCode.Should().Be(HttpStatusCode.NoContent, "the view does not read it");

        (await _client.DeleteAsync($"/api/views/{view}", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await DeleteColumnAsync(table, "price")).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_view_is_changed_to_the_columns_given_and_lists_and_reads_them(bool materialized)
    {
        var table = await CreateTableAsync();
        await InsertAsync(table, "a", 2);
        var view = await CreateViewAsync(new CreateViewApiRequest
        {
            Name = Name("vw"),
            BaseTable = table,
            Materialized = materialized,
            Columns = [new ViewColumnApiSpec { Source = "price", Alias = "price" }, new ViewColumnApiSpec { Source = "note", Alias = "note" }],
        });

        // One more, then one fewer and another type under a name it had.
        await PatchViewAsync(view, new { columns = new object[] { new { source = "price", alias = "price" }, new { source = "note", alias = "note" }, new { expression = "price * 2", alias = "twice", dataType = "integer" } } });
        (await ColumnsAsync(view)).Should().Equal("price:Integer:", "note:Text:", "twice:Integer:price * 2");
        (await RowsAsync(view, "?filter=twice:eq:4")).Should().ContainSingle();

        await PatchViewAsync(view, new { columns = new[] { new { source = "note", alias = "price" } } });
        (await ColumnsAsync(view)).Should().Equal("price:Text:");
        (await RowsAsync(view, "?filter=price:eq:a")).Should().ContainSingle();

        (await DeleteColumnAsync(table, "price")).StatusCode.Should().Be(HttpStatusCode.NoContent, "the view no longer reads it");
    }

    private async Task<List<string>> ColumnsAsync(string view) =>
        [.. (await _client.GetFromJsonAsync<JsonElement>($"/api/views/{view}", Ct)).GetProperty("columns").EnumerateArray()
            .Select(c => $"{c.GetProperty("name")}:{c.GetProperty("dataType")}:{c.GetProperty("expression")}")];

    private static string Name(string prefix) => $"{prefix}_{Guid.NewGuid():N}"[..24];

    private static async Task ShouldBeUsedByViewAsync(HttpResponseMessage response, string view)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        var error = JsonElement.Parse(text);
        error.GetProperty("code").GetString().Should().Be("COLUMN_USED_BY_VIEW");
        error.GetProperty("message").GetString().Should().Contain($"'{view}'");
        PhysicalNameGuard.FindPhysicalNames(text).Should().BeEmpty("the refusal must not carry a physical name");
    }

    private async Task<string> CreateTableAsync()
    {
        var table = Name("vwc");
        var response = await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns =
            [
                new CreateColumnApiRequest { Name = "note", Type = "text", Nullable = true },
                new CreateColumnApiRequest { Name = "price", Type = "integer", Nullable = true },
            ],
        }, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return table;
    }

    private async Task InsertAsync(string table, string note, int price) =>
        (await _client.PostAsJsonAsync($"/api/data/{table}", new Dictionary<string, object?> { ["note"] = note, ["price"] = price }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);

    private async Task<string> CreateViewAsync(CreateViewApiRequest request)
    {
        var response = await _client.PostAsJsonAsync("/api/views", request, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return request.Name;
    }

    private async Task PatchViewAsync(string view, object change)
    {
        var response = await _client.PatchAsJsonAsync($"/api/views/{view}", change, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    private async Task<HttpResponseMessage> PatchColumnAsync(string table, string column, string? name = null, string? type = null)
    {
        var current = await _client.GetFromJsonAsync<JsonElement>($"/api/schema/tables/{table}", Ct);
        return await _client.PatchAsJsonAsync(
            $"/api/schema/tables/{table}/columns/{Uri.EscapeDataString(column)}",
            new UpdateColumnApiRequest { Name = name, Type = type, Version = current.GetProperty("version").GetInt32() },
            Ct);
    }

    private async Task<HttpStatusCode> RenameTableAsync(string table, string name)
    {
        var current = await _client.GetFromJsonAsync<JsonElement>($"/api/schema/tables/{table}", Ct);
        return (await _client.PatchAsJsonAsync($"/api/schema/tables/{table}", new { name, version = current.GetProperty("version").GetInt32() }, Ct)).StatusCode;
    }

    private Task<HttpResponseMessage> DeleteColumnAsync(string table, string column) =>
        _client.DeleteAsync($"/api/schema/tables/{table}/columns/{column}", Ct);

    private async Task RenameThroughManagerAsync(string table, string from, string to)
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

    private async Task<List<JsonElement>> RowsAsync(string view, string query = "")
    {
        var response = await _client.GetAsync($"/api/views/{view}/data{query}", Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return [.. JsonElement.Parse(text).GetProperty("data").EnumerateArray()];
    }

    private async Task<List<string>> ReadAsync(string view) =>
        [.. (await RowsAsync(view)).Select(r => string.Join(':', ((string[])["note", "price", "qualified", "twice"]).Select(c => r.GetProperty(c).ToString())))];
}
