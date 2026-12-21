using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MorphDB.Service.Models.Api;
using MorphDB.Tests.Fixtures;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// <c>POST /api/batch/data/{table}/replace</c> removes the rows its groups select and inserts its records in one
/// transaction. A table kept as the projection of something else — its rows removed and written again as the source
/// changes — is read by others while that happens; with a remove and an insert as two requests, a reader between them
/// sees the table short.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public sealed class ReplaceRowsContractTests
{
    private readonly HttpClient _client;

    public ReplaceRowsContractTests(ApiIntegrationFixture fixture) => _client = fixture.Api.Client;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private async Task<string> TableAsync(bool keyRequired = true)
    {
        var table = $"rp_{Guid.NewGuid():N}"[..24];
        var created = await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns =
            [
                new CreateColumnApiRequest { Name = "k", Type = "text", Nullable = !keyRequired },
                new CreateColumnApiRequest { Name = "doc", Type = "text" },
                new CreateColumnApiRequest { Name = "n", Type = "integer" },
            ],
        }, Ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        return table;
    }

    private static string Rows(IEnumerable<(string K, string Doc, int N)> rows) =>
        JsonSerializer.Serialize(rows.Select(r => new Dictionary<string, object?> { ["k"] = r.K, ["doc"] = r.Doc, ["n"] = r.N }));

    private async Task<HttpResponseMessage> ReplaceAsync(string table, string body) =>
        await _client.PostAsync($"/api/batch/data/{table}/replace", Json(body), Ct);

    private async Task<long> CountAsync(string table, string? filter = null)
    {
        var url = $"/api/data/{table}?pageSize=1&count=true" + (filter is null ? "" : "&filter=" + Uri.EscapeDataString(filter));
        var page = JsonElement.Parse(await _client.GetStringAsync(url, Ct));
        return page.GetProperty("pagination").GetProperty("totalCount").GetInt64();
    }

    [Fact]
    public async Task A_row_any_group_selects_is_removed_and_the_records_are_inserted()
    {
        var table = await TableAsync();
        (await _client.PostAsync($"/api/batch/data/{table}/insert", Json(Rows([("a", "d1", 1), ("b", "d2", 2), ("c", "d3", 3), ("d", "d4", 4)])), Ct)).EnsureSuccessStatusCode();

        // a by its key, c by its document — two groups — and b by both, counted once.
        var response = await ReplaceAsync(table, """{"remove":[["k:in:[\"a\",\"b\"]"],["doc:in:[\"b2\",\"d2\",\"d3\"]"]],"records":""" + Rows([("a", "d5", 10)]) + "}");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var answer = JsonElement.Parse(await response.Content.ReadAsStringAsync(Ct));
        (answer.GetProperty("removed").GetInt32(), answer.GetProperty("inserted").GetInt32()).Should().Be((3, 1));
        (await CountAsync(table)).Should().Be(2);
        (await CountAsync(table, "k:eq:a")).Should().Be(1);
        (await CountAsync(table, "doc:eq:d5")).Should().Be(1);
    }

    [Fact]
    public async Task A_refused_record_leaves_the_rows_it_would_have_replaced()
    {
        var table = await TableAsync();
        (await _client.PostAsync($"/api/batch/data/{table}/insert", Json(Rows([("a", "d1", 1), ("b", "d2", 2)])), Ct)).EnsureSuccessStatusCode();

        // The second record has no key, which the column requires.
        var response = await ReplaceAsync(table, """{"remove":[["k:in:[\"a\",\"b\"]"]],"records":[{"k":"a","doc":"d3","n":3},{"doc":"d4","n":4}]}""");

        response.IsSuccessStatusCode.Should().BeFalse();
        ((int)response.StatusCode).Should().BeLessThan(500, await response.Content.ReadAsStringAsync(Ct));
        (await CountAsync(table)).Should().Be(2);
        (await CountAsync(table, "doc:eq:d1")).Should().Be(1);
    }

    [Fact]
    public async Task A_group_without_a_condition_or_a_request_with_nothing_to_do_is_refused()
    {
        var table = await TableAsync();
        (await _client.PostAsync($"/api/batch/data/{table}/insert", Json(Rows([("a", "d1", 1)])), Ct)).EnsureSuccessStatusCode();

        var emptyGroup = await ReplaceAsync(table, """{"remove":[[]],"records":[]}""");
        var nothing = await ReplaceAsync(table, """{"remove":[],"records":[]}""");
        var malformed = await ReplaceAsync(table, """{"remove":[["k:in:a,b"]],"records":""" + Rows([("z", "d9", 9)]) + "}");

        emptyGroup.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await emptyGroup.Content.ReadAsStringAsync(Ct)).Should().Contain("FILTER_REQUIRED");
        nothing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await nothing.Content.ReadAsStringAsync(Ct)).Should().Contain("EMPTY_BATCH");
        malformed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await CountAsync(table)).Should().Be(1);
        (await CountAsync(table, "k:eq:z")).Should().Be(0);
    }

    /// <summary>
    /// The rows of a table written again and again while another connection counts them: the reader sees the whole table
    /// every time.
    /// </summary>
    [Fact]
    public async Task A_reader_never_sees_the_table_short_while_its_rows_are_replaced()
    {
        const int size = 2000;
        var table = await TableAsync();
        string Generation(int g) => Rows(Enumerable.Range(0, size).Select(i => ($"k{i}", $"g{g}-{i}", g)));
        (await _client.PostAsync($"/api/batch/data/{table}/insert", Json(Generation(0)), Ct)).EnsureSuccessStatusCode();

        var seen = new List<long>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var reader = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                seen.Add(await CountAsync(table));
            }
        }, Ct);

        for (var g = 1; g <= 4; g++)
        {
            var response = await ReplaceAsync(table, """{"remove":[["n:eq:""" + (g - 1) + "\"]],\"records\":" + Generation(g) + "}");
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        }

        await stop.CancelAsync();
        try
        {
            await reader;
        }
        catch (OperationCanceledException)
        {
        }

        seen.Should().NotBeEmpty();
        seen.Should().OnlyContain(n => n == size);
        (await CountAsync(table, "n:eq:4")).Should().Be(size);
    }
    /// <summary>
    /// What a projection that keeps its table finds when its declaration gains a required field: the table holds rows, and
    /// PostgreSQL will not add a NOT NULL column with no default to it. The answer is a refusal the caller can read, and
    /// the same column added as nullable is taken.
    /// </summary>
    [Fact]
    public async Task A_required_column_added_to_a_table_with_rows_is_refused_and_a_nullable_one_is_taken()
    {
        var table = await TableAsync();
        (await _client.PostAsync($"/api/batch/data/{table}/insert", Json(Rows([("a", "d1", 1)])), Ct)).EnsureSuccessStatusCode();

        var required = await _client.PostAsJsonAsync($"/api/schema/tables/{table}/columns", new AddColumnApiRequest { Name = "extra", Type = "text", Nullable = false }, Ct);
        var nullable = await _client.PostAsJsonAsync($"/api/schema/tables/{table}/columns", new AddColumnApiRequest { Name = "extra", Type = "text" }, Ct);

        var said = await required.Content.ReadAsStringAsync(Ct);
        ((int)required.StatusCode).Should().BeInRange(400, 499, said);
        nullable.IsSuccessStatusCode.Should().BeTrue(await nullable.Content.ReadAsStringAsync(Ct));
    }
}
