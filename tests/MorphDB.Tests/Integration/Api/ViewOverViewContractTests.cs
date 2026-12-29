using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MorphDB.Service.Models.Api;
using MorphDB.Tests.Fixtures;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// A view reads another view as it reads a table, by the names that view gives. It is how a value already aggregated is
/// read again — the average of sums, a share of a total, two child tables added up side by side — which one query over the
/// tables cannot say. What the view underneath may become is held to what the views above read of it.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class ViewOverViewContractTests
{
    private readonly HttpClient _client;

    public ViewOverViewContractTests(ApiIntegrationFixture fixture) => _client = fixture.Api.Client;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Sums_are_averaged_and_compared()
    {
        var totals = await OrderTotalsAsync(await LinesAsync());
        var view = await CreateAsync(new()
        {
            Name = Name("avg"),
            BaseTable = totals,
            Columns =
            [
                new() { Source = "customer", Alias = "customer" },
                new() { Source = "total", Alias = "mean", Aggregation = "avg", DataType = "decimal" },
                new() { Source = $"{totals}.total", Alias = "largest", Aggregation = "max", DataType = "integer" },
            ],
            GroupBy = ["customer"],
        });

        (await ReadAsync(view, "customer", "mean", "largest")).Should().Equal("acme:20:30", "bolt:5:5");
    }

    [Fact]
    public async Task A_row_is_read_beside_the_total_it_is_part_of()
    {
        var lines = await LinesAsync();
        var totals = await OrderTotalsAsync(lines);
        var view = await CreateAsync(new()
        {
            Name = Name("share"),
            BaseTable = lines,
            Columns =
            [
                new() { Source = "order_no", Alias = "order_no" },
                new() { Expression = "amount * 100 / t.total", Alias = "share", DataType = "integer" },
            ],
            Joins = [new() { Table = totals, Alias = "t", JoinType = "Inner", Condition = $"{lines}.order_no = t.order_no" }],
            Filters = [new() { Field = "t.total", Operator = "gt", Value = 9 }],
        });

        (await ReadAsync(view, "order_no", "share")).Should().Equal("o1:40", "o1:60", "o2:33", "o2:66");
    }

    [Fact]
    public async Task Two_child_tables_are_added_up_side_by_side_without_multiplying_each_other()
    {
        var lines = await LinesAsync();
        await InsertAsync(lines, new() { ["order_no"] = "o3", ["customer"] = "bolt", ["amount"] = 5 });
        var perCustomer = await CreateAsync(new()
        {
            Name = Name("sums"),
            BaseTable = lines,
            Columns = [new() { Source = "customer", Alias = "customer" }, new() { Source = "amount", Alias = "total", Aggregation = "sum", DataType = "integer" }],
            GroupBy = ["customer"],
        });
        var visits = await TableAsync(Name("visits"), ("customer", "text"));
        foreach (var customer in (string[])["acme", "acme", "bolt"])
            await InsertAsync(visits, new() { ["customer"] = customer });
        var counts = await CreateAsync(new()
        {
            Name = Name("counts"),
            BaseTable = visits,
            Columns = [new() { Source = "customer", Alias = "customer" }, new() { Source = "_id", Alias = "visits", Aggregation = "count", DataType = "integer" }],
            GroupBy = ["customer"],
        });

        var view = await CreateAsync(new()
        {
            Name = Name("ratio"),
            BaseTable = perCustomer,
            Columns = [new() { Source = "customer", Alias = "customer" }, new() { Expression = $"total / {counts}.visits", Alias = "per_visit", DataType = "integer" }],
            Joins = [new() { Table = counts, Condition = $"{perCustomer}.customer = {counts}.customer" }],
        });

        (await ReadAsync(view, "customer", "per_visit")).Should().Equal("acme:20", "bolt:5");
    }

    [Fact]
    public async Task A_view_that_names_no_columns_has_those_of_the_view_it_reads()
    {
        var totals = await OrderTotalsAsync(await LinesAsync());
        var view = await CreateAsync(new() { Name = Name("all"), BaseTable = totals });

        (await ColumnsAsync(view)).Should().Equal("customer:Text", "order_no:Text", "total:Integer");
        (await ReadAsync(view, "customer", "total")).Should().Equal("acme:10", "acme:30", "bolt:5");
    }

    [Theory]
    [InlineData("_id")]       // the view underneath gives none
    [InlineData("amount")]    // a column of the table underneath it
    public async Task Only_the_names_the_view_gives_can_be_read(string source)
    {
        var totals = await OrderTotalsAsync(await LinesAsync());

        await ShouldBeRefusedAsync(
            await _client.PostAsJsonAsync("/api/views", new CreateViewApiRequest { Name = Name("bad"), BaseTable = totals, Columns = [new() { Source = source, Alias = "x" }] }, Ct),
            "INVALID_EXPRESSION");
    }

    [Fact]
    public async Task A_view_cannot_be_made_to_read_itself()
    {
        var lines = await LinesAsync();
        var a = await PlainAsync(lines);
        var b = await PlainAsync(a);
        var c = await PlainAsync(b);

        foreach (var reads in (string[])[a, c])
        {
            var message = await ShouldBeRefusedAsync(
                await _client.PatchAsJsonAsync($"/api/views/{a}", new { joins = new[] { new { table = reads, alias = "again", condition = "again.amount = 1" } } }, Ct),
                "VALIDATION_ERROR");
            message.Should().Contain(reads == a ? $"'{a}' reads '{a}'" : $"'{a}' reads '{c}' reads '{b}' reads '{a}'");
        }

        (await ReadAsync(c, "order_no", "amount")).Should().HaveCount(4, "the refused change changed nothing");
    }

    [Fact]
    public async Task What_a_view_above_reads_cannot_be_taken_from_under_it()
    {
        var lines = await LinesAsync();
        var lower = await PlainAsync(lines);
        var upper = await CreateAsync(new() { Name = Name("up"), BaseTable = lower, Columns = [new() { Source = "amount", Alias = "amount" }] });

        object Columns(params string[] pairs) => new { columns = pairs.Select(p => p.Split('=')).Select(p => new { source = p[0], alias = p[1] }) };
        foreach (var change in new[] { Columns("order_no=order_no"), Columns("order_no=order_no", "amount=renamed"), Columns("order_no=amount") })
        {
            var message = await ShouldBeRefusedAsync(await _client.PatchAsJsonAsync($"/api/views/{lower}", change, Ct), "COLUMN_USED_BY_VIEW");
            message.Should().Contain("'amount'").And.Contain($"'{lower}'").And.Contain($"'{upper}'");
        }

        (await ColumnsAsync(lower)).Should().Equal("order_no:Text", "amount:Integer");

        // One the view above does not read may go, and one may come before those it does read.
        await PatchAsync(lower, Columns("customer=customer", "amount=amount"));
        (await ReadAsync(upper, "amount")).Should().Equal("10", "20", "4", "6");
        await PatchAsync(lower, new { filters = new[] { new { field = "amount", @operator = "gt", value = 9 } } });
        (await ReadAsync(upper, "amount")).Should().Equal("10", "20");
        await PatchAsync(upper, new { limit = 10 });
        (await ReadAsync(upper, "amount")).Should().Equal("10", "20");
    }

    [Fact]
    public async Task Views_above_views_above_are_put_back_in_the_order_they_read_each_other()
    {
        var lines = await LinesAsync();
        var a = await PlainAsync(lines);
        var b = await PlainAsync(a);
        var top = await CreateAsync(new()
        {
            Name = Name("top"),
            BaseTable = b,
            Columns = [new() { Source = "order_no", Alias = "order_no" }, new() { Source = $"{a}.amount", Alias = "amount" }],
            Joins = [new() { Table = a, JoinType = "Inner", Condition = $"{a}.amount = {b}.amount" }],
        });

        await PatchAsync(a, new { columns = new[] { new { source = "customer", alias = "customer" }, new { source = "amount", alias = "amount" }, new { source = "order_no", alias = "order_no" } } });

        (await ReadAsync(top, "order_no", "amount")).Should().Equal("o1:4", "o1:6", "o2:10", "o2:20");
    }

    [Fact]
    public async Task A_view_follows_the_rename_of_a_view_it_reads()
    {
        var lower = await PlainAsync(await LinesAsync());
        var upper = await CreateAsync(new()
        {
            Name = Name("up"),
            BaseTable = lower,
            Columns = [new() { Source = $"{lower}.order_no", Alias = "order_no" }, new() { Expression = $"{lower}.amount + 1", Alias = "more", DataType = "integer" }],
        });
        var renamed = Name("renamed");

        await PatchAsync(lower, new { name = renamed });

        (await _client.GetFromJsonAsync<JsonElement>($"/api/views/{upper}", Ct)).GetProperty("baseTable").GetString().Should().Be(renamed);
        await PatchAsync(upper, new { limit = 10 });
        (await ReadAsync(upper, "order_no", "more")).Should().Equal("o1:5", "o1:7", "o2:11", "o2:21");
    }

    [Fact]
    public async Task A_view_is_not_renamed_to_a_name_its_reader_uses_for_something_else()
    {
        var lines = await LinesAsync();
        var lower = await PlainAsync(lines);
        var upper = await CreateAsync(new()
        {
            Name = Name("up"),
            BaseTable = lines,
            Columns = [new() { Source = "l.amount", Alias = "amount" }],
            Joins = [new() { Table = lower, Alias = "l", Condition = "l.amount = 1" }],
        });

        // The name of the table it reads beside the view.
        (await ShouldBeRefusedAsync(await _client.PatchAsJsonAsync($"/api/views/{lower}", new { name = lines }, Ct), "VIEW_USED_BY_VIEW"))
            .Should().Contain($"'{upper}'");
    }

    [Fact]
    public async Task A_view_another_reads_is_not_deleted_until_that_one_is_gone()
    {
        var lower = await PlainAsync(await LinesAsync());
        var upper = await PlainAsync(lower);

        (await ShouldBeRefusedAsync(await _client.DeleteAsync($"/api/views/{lower}", Ct), "VIEW_HAS_DEPENDENTS")).Should().Contain($"'{upper}'");
        (await ReadAsync(upper, "amount")).Should().HaveCount(4);

        (await _client.DeleteAsync($"/api/views/{upper}", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await _client.DeleteAsync($"/api/views/{lower}", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_table_given_the_name_of_a_view_later_does_not_take_its_place()
    {
        var lines = await LinesAsync();
        var lower = await PlainAsync(lines);
        var upper = await PlainAsync(lower);
        await TableAsync(lower, ("order_no", "text"), ("amount", "integer"));

        await PatchAsync(upper, new { limit = 10 });
        (await ReadAsync(upper, "amount")).Should().HaveCount(4, "it reads the view it read before");

        // The table's own rename is not the view's, and a new view of that name reads the table.
        var over = await PlainAsync(lower);
        (await ReadAsync(over, "amount")).Should().BeEmpty();
        var version = (await _client.GetFromJsonAsync<JsonElement>($"/api/schema/tables/{lower}", Ct)).GetProperty("version").GetInt32();
        var moved = Name("moved");
        (await _client.PatchAsJsonAsync($"/api/schema/tables/{lower}", new { name = moved, version }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _client.GetFromJsonAsync<JsonElement>($"/api/views/{upper}", Ct)).GetProperty("baseTable").GetString().Should().Be(lower);
        (await _client.GetFromJsonAsync<JsonElement>($"/api/views/{over}", Ct)).GetProperty("baseTable").GetString().Should().Be(moved);
    }

    [Fact]
    public async Task A_materialized_view_is_not_read_by_a_view_and_may_read_one()
    {
        var lines = await LinesAsync();
        var lower = await PlainAsync(lines);
        var copy = await CreateAsync(new()
        {
            Name = Name("copy"),
            BaseTable = lower,
            Materialized = true,
            Columns = [new() { Source = "amount", Alias = "amount" }],
        });

        (await ShouldBeRefusedAsync(
            await _client.PostAsJsonAsync("/api/views", new CreateViewApiRequest { Name = Name("over"), BaseTable = copy, Columns = [new() { Source = "amount", Alias = "amount" }] }, Ct),
            "VALIDATION_ERROR")).Should().Contain("materialized");

        // Another shape for the view underneath takes the copy down and puts it back, filled and with its index.
        await PatchAsync(lower, new { columns = new[] { new { source = "amount", alias = "amount" } }, filters = new[] { new { field = "amount", @operator = "gt", value = 9 } } });
        (await ReadAsync(copy, "amount")).Should().Equal("10", "20");
        await InsertAsync(lines, new() { ["order_no"] = "o9", ["customer"] = "acme", ["amount"] = 99 });
        (await _client.PostAsync($"/api/views/{copy}/refresh?concurrent=true", null, Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ReadAsync(copy, "amount")).Should().Equal("10", "20", "99");
        (await _client.GetFromJsonAsync<JsonElement>($"/api/views/{copy}/stale", Ct)).GetProperty("isStale").GetBoolean().Should().BeFalse();

        await PatchAsync(lower, new { limit = 1 });
        (await _client.GetFromJsonAsync<JsonElement>($"/api/views/{copy}/stale", Ct)).GetProperty("isStale").GetBoolean().Should().BeTrue("the view it reads has changed");
    }

    [Fact]
    public async Task Two_views_changed_at_once_to_read_each_other_are_not_both_changed()
    {
        var lines = await LinesAsync();
        var (a, b) = (await PlainAsync(lines), await PlainAsync(lines));
        Task<HttpResponseMessage> JoinAsync(string view, string to) => _client.PatchAsJsonAsync(
            $"/api/views/{view}", new { joins = new[] { new { table = to, alias = "other", condition = "other.amount = 1" } } }, Ct);

        var answers = await Task.WhenAll(JoinAsync(a, b), JoinAsync(b, a));

        answers.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.BadRequest]);
        (await ReadAsync(a, "amount")).Should().NotBeEmpty();
        (await ReadAsync(b, "amount")).Should().NotBeEmpty();
    }

    /// <summary>Four lines of two orders of one customer: o1 = 4 + 6 and o2 = 10 + 20.</summary>
    private async Task<string> LinesAsync()
    {
        var table = await TableAsync(Name("lines"), ("order_no", "text"), ("customer", "text"), ("amount", "integer"));
        foreach (var (order, amount) in ((string, int)[])[("o1", 4), ("o1", 6), ("o2", 10), ("o2", 20)])
            await InsertAsync(table, new() { ["order_no"] = order, ["customer"] = "acme", ["amount"] = amount });
        return table;
    }

    private async Task<string> OrderTotalsAsync(string lines)
    {
        await InsertAsync(lines, new() { ["order_no"] = "o3", ["customer"] = "bolt", ["amount"] = 5 });
        return await CreateAsync(new()
        {
            Name = Name("totals"),
            BaseTable = lines,
            Columns =
            [
                new() { Source = "customer", Alias = "customer" },
                new() { Source = "order_no", Alias = "order_no" },
                new() { Source = "amount", Alias = "total", Aggregation = "sum", DataType = "integer" },
            ],
            GroupBy = ["customer", "order_no"],
        });
    }

    private Task<string> PlainAsync(string over) => CreateAsync(new()
    {
        Name = Name("plain"),
        BaseTable = over,
        Columns = [new() { Source = "order_no", Alias = "order_no" }, new() { Source = "amount", Alias = "amount" }],
    });

    private static string Name(string prefix) => $"{prefix}_{Guid.NewGuid():N}"[..24];

    private async Task<string> TableAsync(string name, params (string Name, string Type)[] columns)
    {
        var response = await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = name,
            Columns = [.. columns.Select(c => new CreateColumnApiRequest { Name = c.Name, Type = c.Type, Nullable = true })],
        }, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return name;
    }

    private async Task InsertAsync(string table, Dictionary<string, object?> row) =>
        (await _client.PostAsJsonAsync($"/api/data/{table}", row, Ct)).StatusCode.Should().Be(HttpStatusCode.Created);

    private async Task<string> CreateAsync(CreateViewApiRequest request)
    {
        var response = await _client.PostAsJsonAsync("/api/views", request, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return request.Name;
    }

    private async Task PatchAsync(string view, object change)
    {
        var response = await _client.PatchAsJsonAsync($"/api/views/{view}", change, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<string> ShouldBeRefusedAsync(HttpResponseMessage response, string code)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        JsonElement.Parse(text).GetProperty("code").GetString().Should().Be(code, text);
        PhysicalNameGuard.FindPhysicalNames(text).Should().BeEmpty("the refusal must not carry a physical name");
        return JsonElement.Parse(text).GetProperty("message").GetString()!;
    }

    private async Task<List<string>> ColumnsAsync(string view) =>
        [.. (await _client.GetFromJsonAsync<JsonElement>($"/api/views/{view}", Ct)).GetProperty("columns").EnumerateArray()
            .Select(c => $"{c.GetProperty("name")}:{c.GetProperty("dataType")}")];

    /// <summary>The view's rows, the columns given joined by a colon, in the order of that text; a number without its scale.</summary>
    private async Task<List<string>> ReadAsync(string view, params string[] columns)
    {
        var response = await _client.GetAsync($"/api/views/{view}/data", Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return [.. JsonElement.Parse(text).GetProperty("data").EnumerateArray()
            .Select(r => string.Join(':', columns.Select(c => r.GetProperty(c) is { ValueKind: JsonValueKind.Number } n ? n.GetDecimal().ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) : r.GetProperty(c).ToString())))
            .Order(StringComparer.Ordinal)];
    }
}
