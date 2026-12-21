using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MorphDB.Core.Abstractions;
using MorphDB.Service.Models.Api;
using MorphDB.Tests.Fixtures;
using static MorphDB.Tests.Integration.RowLevelSecurityHarness;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// Every write door goes through the same pipeline, so a value that cannot be read as its column's
/// type is refused the same way through each — by the column's logical name, never PostgreSQL's
/// physical one. A bulk import used to bind such a value as text and carry PostgreSQL's own error,
/// physical column name and all, in the job's <c>errorDetails</c>; and a JSON import handed a date or
/// an id column a string, which PostgreSQL refused although the same row posted singly was written.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class WriteDoorTypeContractTests
{
    private const string Refusal = "Field 'qty' holds integer values; the value given cannot be read as one.";

    private readonly ApiIntegrationFixture _fixture;
    private readonly HttpClient _client;
    private readonly RowLevelSecurityHarness _rls;

    public WriteDoorTypeContractTests(ApiIntegrationFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Api.Client;
        _rls = new RowLevelSecurityHarness(fixture.Postgres);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IBulkJobExecutor Executor => _fixture.Api.Services.GetRequiredService<IBulkJobExecutor>();

    private async Task<string> CreateTableAsync()
    {
        var table = $"doortype_{Guid.NewGuid():N}"[..30];
        var created = await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns =
            [
                new CreateColumnApiRequest { Name = "code", Type = "text", Nullable = false },
                new CreateColumnApiRequest { Name = "qty", Type = "integer" },
                new CreateColumnApiRequest { Name = "due", Type = "date" },
                new CreateColumnApiRequest { Name = "ref", Type = "uuid" },
            ],
        }, Ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        return table;
    }

    /// <summary>Requests an import, carries it out as the job processor does, and returns its status.</summary>
    private async Task<JsonElement> ImportAsync(string table, string format, string contentType, string body)
    {
        var requested = await _client.PostAsync($"/api/bulk/{table}/import/{format}",
            new StringContent(body, Encoding.UTF8, contentType), Ct);
        requested.StatusCode.Should().Be(HttpStatusCode.Accepted, await requested.Content.ReadAsStringAsync(Ct));
        var jobId = JsonElement.Parse(await requested.Content.ReadAsStringAsync(Ct)).GetProperty("jobId").GetGuid();

        await As(null, async () =>
        {
            var pending = await Executor.GetPendingImportJobsAsync(int.MaxValue, Ct);
            var job = pending.Should().ContainSingle(j => j.JobId == jobId).Which;
            await _rls.JobProcessor.ProcessImportJobAsync(Executor, job, Ct);
        });

        var status = await _client.GetAsync($"/api/bulk/import/{jobId}", Ct);
        status.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonElement.Parse(await status.Content.ReadAsStringAsync(Ct));
    }

    private static string FirstRowError(JsonElement status) =>
        status.GetProperty("errorDetails")[0].GetProperty("error").GetString()!;

    [Fact]
    public async Task A_value_that_is_not_its_columns_type_is_refused_the_same_way_through_every_door()
    {
        var table = await CreateTableAsync();

        var single = await _client.PostAsJsonAsync($"/api/data/{table}", new { code = "s", qty = "many" }, Ct);
        single.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await single.Content.ReadAsStringAsync(Ct)).Should().Contain(Refusal);

        var batch = await _client.PostAsJsonAsync($"/api/batch/data/{table}/insert", new[] { new { code = "b", qty = "many" } }, Ct);
        batch.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await batch.Content.ReadAsStringAsync(Ct)).Should().Contain(Refusal);

        var csv = await ImportAsync(table, "csv", "text/csv", "code,qty\nc1,1\nc2,many\n");
        csv.GetProperty("successCount").GetInt64().Should().Be(1);
        FirstRowError(csv).Should().Contain(Refusal).And.NotContain("col_");

        var json = await ImportAsync(table, "json", "application/json", """[{"code":"j1","qty":"many"},{"code":"j2","qty":2}]""");
        json.GetProperty("successCount").GetInt64().Should().Be(1);
        FirstRowError(json).Should().Contain(Refusal).And.NotContain("col_");
    }

    [Fact]
    public async Task A_json_import_writes_date_and_id_values_as_a_single_json_write_does()
    {
        var table = await CreateTableAsync();
        var reference = Guid.NewGuid();

        var status = await ImportAsync(table, "json", "application/json",
            $$"""[{"code":"d1","due":"2026-01-15","ref":"{{reference}}"}]""");

        status.GetProperty("errorCount").GetInt64().Should().Be(0, status.ToString());
        status.GetProperty("successCount").GetInt64().Should().Be(1);

        var rows = await _client.GetAsync($"/api/data/{table}?filter=code:eq:d1", Ct);
        var data = JsonElement.Parse(await rows.Content.ReadAsStringAsync(Ct)).GetProperty("data")[0].GetProperty("data");
        data.GetProperty("ref").GetGuid().Should().Be(reference);
        data.GetProperty("due").GetString().Should().StartWith("2026-01-15");
    }

    /// <summary>
    /// JSON lets a string hold half of a surrogate pair as an escape; no text can, and PostgreSQL's <c>jsonb</c>
    /// refuses it. In a text column it was refused by name; inside a value for a JSON column it answered 500.
    /// </summary>
    [Fact]
    public async Task A_json_value_holding_half_a_surrogate_pair_is_refused_by_name()
    {
        const string refusal = "Field 'payload' holds json values; the value given cannot be read as one.";
        var table = $"doorjson_{Guid.NewGuid():N}"[..30];
        var created = await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns = [new CreateColumnApiRequest { Name = "code", Type = "text", Nullable = false }, new CreateColumnApiRequest { Name = "payload", Type = "json" }],
        }, Ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        const string row = """{"code":"s","payload":{"note":"x\ud800"}}""";
        static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

        var single = await _client.PostAsync($"/api/data/{table}", Json(row), Ct);
        single.StatusCode.Should().Be(HttpStatusCode.BadRequest, await single.Content.ReadAsStringAsync(Ct));
        (await single.Content.ReadAsStringAsync(Ct)).Should().Contain(refusal);

        var batch = await _client.PostAsync($"/api/batch/data/{table}/insert", Json($"[{row}]"), Ct);
        batch.StatusCode.Should().Be(HttpStatusCode.BadRequest, await batch.Content.ReadAsStringAsync(Ct));
        (await batch.Content.ReadAsStringAsync(Ct)).Should().Contain(refusal);

        var whole = await _client.PostAsync($"/api/data/{table}", Json("""{"code":"ok","payload":{"note":"\ud83d\ude00"}}"""), Ct);
        whole.StatusCode.Should().Be(HttpStatusCode.Created, "a whole pair is a character");
        var rows = await _client.GetAsync($"/api/data/{table}", Ct);
        (await rows.Content.ReadAsStringAsync(Ct)).Should().NotContain("\"code\":\"s\"", "a refused row is not stored");
    }

    /// <summary>
    /// Half of a surrogate pair — in a JSON column's value, in a member name inside it, in a top-level member name and
    /// in a text value — sent as raw JSON through every door that writes rows: none answers a server fault and none
    /// stores or changes a row. (Each door says the refusal its own way; the wording is held where the door is tested.)
    /// </summary>
    [Theory]
    [InlineData("""{"code":"s","payload":{"note":"x\ud800"}}""", """{"payload":{"note":"x\ud800"}}""")]
    [InlineData("""{"code":"s","payload":{"\ud800":1}}""", """{"payload":{"\ud800":1}}""")]
    [InlineData("""{"code":"s","\ud800":1}""", """{"\ud800":1}""")]
    [InlineData("""{"code":"s\ud800"}""", """{"code":"s\ud800"}""")]
    public async Task Half_a_surrogate_pair_is_a_fault_at_no_door_and_changes_no_row(string row, string change)
    {
        var table = $"doorpair_{Guid.NewGuid():N}"[..30];
        var created = await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns = [new CreateColumnApiRequest { Name = "code", Type = "text", Nullable = false, Unique = true }, new CreateColumnApiRequest { Name = "payload", Type = "json" }],
        }, Ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var kept = await _client.PostAsJsonAsync($"/api/data/{table}", new { code = "kept" }, Ct);
        var id = JsonElement.Parse(await kept.Content.ReadAsStringAsync(Ct)).GetProperty("id").GetGuid();
        var set = string.Concat(table.Split('_').Select(p => p.Length > 0 ? char.ToUpperInvariant(p[0]) + p[1..].ToLowerInvariant() : p));
        static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
        var operations = "{\"operations\":[{\"method\":\"INSERT\",\"table\":\"" + table + "\",\"data\":" + row + "}]}";
        const string mutation = "mutation($table: String!, $data: Any!) { createRecord(table: $table, data: $data) { success error errorCode } }";

        var doors = new (string Name, Func<Task<HttpResponseMessage>> Send)[]
        {
            ("single insert", () => _client.PostAsync($"/api/data/{table}", Json(row), Ct)),
            ("update", () => _client.PatchAsync($"/api/data/{table}/{id}", Json(change), Ct)),
            ("batch operations", () => _client.PostAsync("/api/batch/data", Json(operations), Ct)),
            ("batch insert", () => _client.PostAsync($"/api/batch/data/{table}/insert", Json($"[{row}]"), Ct)),
            ("batch replace", () => _client.PostAsync($"/api/batch/data/{table}/replace", Json("{\"remove\":[[\"code:eq:replace-none\"]],\"records\":[" + row + "]}"), Ct)),
            ("update by filter", () => _client.PatchAsync($"/api/batch/data/{table}", Json("{\"data\":" + change + ",\"filter\":[\"code:eq:kept\"]}"), Ct)),
            ("upsert", () => _client.PutAsync($"/api/batch/data/{table}", Json("{\"data\":" + row + ",\"keyColumns\":[\"code\"]}"), Ct)),
            ("seed", () => _client.PostAsync($"/api/batch/data/{table}/seed", Json("{\"records\":[" + row + "],\"keyColumns\":[\"code\"]}"), Ct)),
            ("transaction", () => _client.PostAsync("/api/batch/transaction", Json(operations), Ct)),
            ("odata post", () => _client.PostAsync($"/odata/{set}", Json(row), Ct)),
            ("odata patch", () => _client.PatchAsync($"/odata/{set}({id})", Json(change), Ct)),
            ("odata batch", () => _client.PostAsync("/odata/$batch", Json(
                "{\"requests\":[{\"id\":\"a\",\"method\":\"POST\",\"url\":\"" + set + "\",\"body\":" + row + "},"
                + "{\"id\":\"b\",\"method\":\"PATCH\",\"url\":\"" + set + "(" + id + ")\",\"body\":" + change + "}]}"), Ct)),
            ("graphql", () => _client.PostAsync("/graphql", Json("{\"query\":\"" + mutation + "\",\"variables\":{\"table\":\"" + table + "\",\"data\":" + row + "}}"), Ct)),
        };
        foreach (var (name, send) in doors)
        {
            using var response = await send();
            ((int)response.StatusCode).Should().BeLessThan(500, $"{name}: {await response.Content.ReadAsStringAsync(Ct)}");
        }

        foreach (var (format, type, body) in new[] { ("json", "application/json", $"[{row}]"), ("ndjson", "application/x-ndjson", row + "\n") })
        {
            var status = await ImportAsync(table, format, type, body);
            status.GetProperty("successCount").GetInt64().Should().Be(0, $"{format} import: {status}");
        }

        var rows = JsonElement.Parse(await _client.GetStringAsync($"/api/data/{table}?pageSize=100", Ct)).GetProperty("data");
        rows.GetArrayLength().Should().Be(1, "no door stored the row");
        var data = rows[0].GetProperty("data");
        data.GetProperty("code").GetString().Should().Be("kept", "no door changed the row there was");
        (data.TryGetProperty("payload", out var payload) ? payload.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null, "no door changed the row there was");
    }
}
