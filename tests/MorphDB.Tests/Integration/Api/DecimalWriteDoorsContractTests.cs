using System.Globalization;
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
/// A decimal column stores the number it was given or refuses the write — through every door that writes a row.
/// A number that needs more digits than the column's values hold used to be rounded and stored with a success
/// (<c>1e-30</c> as zero), so the row a caller read back was not the row it wrote. How a number is spelled does not
/// matter: <c>1e3</c>, <c>1000</c> and <c>1000.00</c> are one value.
/// <para>
/// Every row is sent as the JSON text written here, because a serializer would respell the number before it left.
/// </para>
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class DecimalWriteDoorsContractTests
{
    private const string TwentyEightPlaces = "0.1234567890123456789012345678";

    /// <summary>A spelling, and the value a decimal column holds for it.</summary>
    private static readonly (string Written, string Stored)[] Held =
    [
        ("1e3", "1000"),
        ("1000.00", "1000"),
        ("-0", "0"),
        ("0.10", "0.1"),
        ("12345678901234567890.5", "12345678901234567890.5"),
        (TwentyEightPlaces, TwentyEightPlaces),
    ];

    /// <summary>Numbers a decimal column would have to round: too small, one digit too many, too many digits.</summary>
    private static readonly string[] NotHeld =
    [
        "1e-30",
        "9.9999999999999999999999999999",
        "123456789012345678901234567890.5",
    ];

    private static readonly string[] ByCode = ["code"];

    private readonly ApiIntegrationFixture _fixture;
    private readonly HttpClient _client;
    private readonly RowLevelSecurityHarness _rls;

    public DecimalWriteDoorsContractTests(ApiIntegrationFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Api.Client;
        _rls = new RowLevelSecurityHarness(fixture.Postgres);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IBulkJobExecutor Executor => _fixture.Api.Services.GetRequiredService<IBulkJobExecutor>();

    private sealed record Outcome(bool Written, string Said);

    /// <summary>Writes a row whose <c>code</c> is the given code and whose <c>amt</c> is the number as written.</summary>
    private delegate Task<Outcome> Door(string table, string code, string number);

    public static TheoryData<string> DoorNames =>
    [
        "single insert", "rest patch", "batch insert", "batch operations", "update by filter", "seed", "upsert", "transaction",
        "csv import", "json import", "ndjson import", "odata post", "odata patch", "graphql variable", "graphql literal", "graphql update",
    ];

    [Theory]
    [MemberData(nameof(DoorNames))]
    public async Task A_number_a_decimal_column_holds_is_stored_as_written_however_it_is_spelled(string door)
    {
        var table = await CreateTableAsync();
        var failures = new List<string>();

        foreach (var ((written, stored), i) in Held.Select((h, i) => (h, i)))
        {
            var code = $"h{i}";
            var outcome = await SendAsync(door, table, code, written);
            if (!outcome.Written)
            {
                failures.Add($"{written}: refused — {Trim(outcome.Said)}");
                continue;
            }

            var read = await StoredAsync(table, code);
            if (read is null || decimal.Parse(read, NumberStyles.Float, CultureInfo.InvariantCulture) != decimal.Parse(stored, CultureInfo.InvariantCulture))
            {
                failures.Add($"{written}: stored as {read ?? "nothing"}");
            }
            else if (written == TwentyEightPlaces && read != TwentyEightPlaces)
            {
                failures.Add($"{written}: read back as {read}");
            }
        }

        failures.Should().BeEmpty($"{door}:\n{string.Join("\n", failures)}");
    }

    [Theory]
    [MemberData(nameof(DoorNames))]
    public async Task A_number_a_decimal_column_would_round_is_refused_with_the_column_named(string door)
    {
        var table = await CreateTableAsync();
        var failures = new List<string>();

        foreach (var (written, i) in NotHeld.Select((n, i) => (n, i)))
        {
            var code = $"n{i}";
            var outcome = await SendAsync(door, table, code, written);
            var read = await StoredAsync(table, code);
            if (outcome.Written || (read is not null && read != "5"))
            {
                failures.Add($"{written}: written as {read} — {Trim(outcome.Said)}");
            }
            else if (!outcome.Said.Contains("amt", StringComparison.Ordinal) || outcome.Said.Contains("col_", StringComparison.Ordinal))
            {
                failures.Add($"{written}: refused without naming 'amt' by its logical name — {Trim(outcome.Said)}");
            }
            else if (!outcome.Said.Contains("decimal values", StringComparison.Ordinal) || outcome.Said.Contains("INTERNAL_ERROR", StringComparison.Ordinal))
            {
                failures.Add($"{written}: refused without saying the column holds decimal values — {Trim(outcome.Said)}");
            }
            else if (!outcome.Said.Contains(door switch { "transaction" => "TYPE_MISMATCH", "single insert" or "rest patch" or "update by filter" => "VALIDATION_ERROR", _ => "amt" }, StringComparison.Ordinal))
            {
                failures.Add($"{written}: refused without the code a value of the wrong type has — {Trim(outcome.Said)}");
            }
        }

        failures.Should().BeEmpty($"{door}:\n{string.Join("\n", failures)}");
    }

    /// <summary>A decimal column that is unique, or the key of an upsert, reads the number before any check of its own does.</summary>
    [Fact]
    public async Task A_number_a_unique_decimal_column_would_round_is_refused_not_a_failure()
    {
        var table = $"decu_{Guid.NewGuid():N}"[..30];
        (await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns = [new CreateColumnApiRequest { Name = "amt", Type = "decimal", Nullable = false, Unique = true }],
        }, Ct)).EnsureSuccessStatusCode();

        var single = await _client.PostAsync($"/api/data/{table}", Json("""{"amt":1e-30}"""), Ct);
        var upsert = await _client.PutAsync($"/api/batch/data/{table}", Json("""{"data":{"amt":1e-30},"keyColumns":["amt"]}"""), Ct);
        var seed = await _client.PostAsync($"/api/batch/data/{table}/seed", Json("""{"records":[{"amt":1e-30}],"keyColumns":["amt"]}"""), Ct);

        single.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest, await single.Content.ReadAsStringAsync(Ct));
        upsert.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest, await upsert.Content.ReadAsStringAsync(Ct));
        (await HttpAsync(seed)).Should().Match<Outcome>(o => !o.Written && o.Said.Contains("amt") && !o.Said.Contains("INTERNAL_ERROR"));
        (await _client.GetStringAsync($"/api/data/{table}", Ct)).Should().Contain("\"data\":[]");
    }

    // ---- the doors -------------------------------------------------------------------------------------------------

    private async Task<Outcome> SendAsync(string door, string table, string code, string number)
    {
        var row = $$"""{"code":"{{code}}","amt":{{number}}}""";
        var change = $$"""{"amt":{{number}}}""";
        var set = string.Concat(table.Split('_').Select(p => p.Length > 0 ? char.ToUpperInvariant(p[0]) + p[1..].ToLowerInvariant() : p));

        return door switch
        {
            "single insert" => await HttpAsync(await _client.PostAsync($"/api/data/{table}", Json(row), Ct)),
            "rest patch" => await HttpAsync(await _client.PatchAsync($"/api/data/{table}/{await ExistingAsync(table, code)}", Json(change), Ct)),
            "batch insert" => await HttpAsync(await _client.PostAsync($"/api/batch/data/{table}/insert", Json($"[{row}]"), Ct)),
            "batch operations" => await HttpAsync(await _client.PostAsync("/api/batch/data",
                Json($$"""{"operations":[{"method":"INSERT","table":"{{table}}","data":{{row}}}]}"""), Ct)),
            "update by filter" => await UpdateByFilterAsync(table, code, change),
            "seed" => await HttpAsync(await _client.PostAsync($"/api/batch/data/{table}/seed",
                Json($$"""{"records":[{{row}}],"keyColumns":["code"]}"""), Ct)),
            "upsert" => await HttpAsync(await _client.PutAsync($"/api/batch/data/{table}",
                Json($$"""{"data":{{row}},"keyColumns":["code"]}"""), Ct)),
            "transaction" => await HttpAsync(await _client.PostAsync("/api/batch/transaction",
                Json($$"""{"operations":[{"method":"INSERT","table":"{{table}}","data":{{row}}}]}"""), Ct)),
            "csv import" => await ImportAsync(table, "csv", "text/csv", $"code,amt\n{code},{number}\n"),
            "json import" => await ImportAsync(table, "json", "application/json", $"[{row}]"),
            "ndjson import" => await ImportAsync(table, "ndjson", "application/x-ndjson", row + "\n"),
            "odata post" => await HttpAsync(await _client.PostAsync($"/odata/{set}", Json(row), Ct)),
            "odata patch" => await HttpAsync(await _client.PatchAsync($"/odata/{set}({await ExistingAsync(table, code)})", Json(change), Ct)),
            "graphql variable" => await GraphQlAsync("createRecord", WithVariables(
                "mutation($table: String!, $data: Any!) { createRecord(table: $table, data: $data) { success error errorCode } }",
                $$"""{"table":"{{table}}","data":{{row}} }""")),
            "graphql literal" => await GraphQlAsync("createRecord", JsonSerializer.Serialize(new
            {
                query = $$"""mutation { createRecord(table: "{{table}}", data: { code: "{{code}}", amt: {{number}} }) { success error errorCode } }""",
            })),
            "graphql update" => await GraphQlAsync("updateRecord", WithVariables(
                "mutation($table: String!, $id: UUID!, $data: Any!) { updateRecord(table: $table, id: $id, data: $data) { success error errorCode } }",
                $$"""{"table":"{{table}}","id":"{{await ExistingAsync(table, code)}}","data":{{change}} }""")),
            _ => throw new ArgumentOutOfRangeException(nameof(door), door, null),
        };
    }

    /// <summary>A row for an updating door to change: its <c>amt</c> is 5 until the update is written.</summary>
    private async Task<Guid> ExistingAsync(string table, string code)
    {
        var created = await _client.PostAsync($"/api/data/{table}", Json($$"""{"code":"{{code}}","amt":5}"""), Ct);
        created.EnsureSuccessStatusCode();
        return JsonElement.Parse(await created.Content.ReadAsStringAsync(Ct)).GetProperty("id").GetGuid();
    }

    private async Task<Outcome> UpdateByFilterAsync(string table, string code, string change)
    {
        await ExistingAsync(table, code);
        return await HttpAsync(await _client.PatchAsync($"/api/batch/data/{table}",
            Json($$"""{"data":{{change}},"filter":["code:eq:{{code}}"]}"""), Ct));
    }

    private static async Task<Outcome> HttpAsync(HttpResponseMessage response)
    {
        var said = await response.Content.ReadAsStringAsync(Ct);
        if (!response.IsSuccessStatusCode)
        {
            return new Outcome(false, said);
        }

        if (string.IsNullOrWhiteSpace(said))
        {
            return new Outcome(true, said);
        }

        using var body = JsonDocument.Parse(said);
        var root = body.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return new Outcome(true, said);
        }

        // Batch-shaped answers report each operation; a refusal there is a failed result.
        var refused =
            (root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
            || (root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array
                && results.EnumerateArray().Any(r => r.TryGetProperty("success", out var ok) && !ok.GetBoolean()))
            || (root.TryGetProperty("failureCount", out var failures) && failures.GetInt32() > 0)
            || (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0);
        return new Outcome(!refused, said);
    }

    private async Task<Outcome> GraphQlAsync(string mutation, string request)
    {
        var response = await _client.PostAsync("/graphql", Json(request), Ct);
        var said = await response.Content.ReadAsStringAsync(Ct);
        using var doc = JsonDocument.Parse(said);
        var ok = doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
            && data.GetProperty(mutation).GetProperty("success").GetBoolean();
        return new Outcome(ok, said);
    }

    /// <summary>Requests an import, carries it out as the job processor does, and reports its status.</summary>
    private async Task<Outcome> ImportAsync(string table, string format, string contentType, string body)
    {
        var requested = await _client.PostAsync($"/api/bulk/{table}/import/{format}", new StringContent(body, Encoding.UTF8, contentType), Ct);
        requested.EnsureSuccessStatusCode();
        var jobId = JsonElement.Parse(await requested.Content.ReadAsStringAsync(Ct)).GetProperty("jobId").GetGuid();
        await As(null, async () =>
        {
            var job = (await Executor.GetPendingImportJobsAsync(int.MaxValue, Ct)).Single(j => j.JobId == jobId);
            await _rls.JobProcessor.ProcessImportJobAsync(Executor, job, Ct);
        });
        var status = await _client.GetStringAsync($"/api/bulk/import/{jobId}", Ct);
        using var doc = JsonDocument.Parse(status);
        return new Outcome(doc.RootElement.GetProperty("errorCount").GetInt64() == 0, status);
    }

    /// <summary>The <c>amt</c> of the row with the given code, as the service writes it; nothing when there is no such row.</summary>
    private async Task<string?> StoredAsync(string table, string code)
    {
        using var doc = JsonDocument.Parse(await _client.GetStringAsync($"/api/data/{table}?filter=code:eq:{code}", Ct));
        var rows = doc.RootElement.GetProperty("data");
        return rows.GetArrayLength() == 0 ? null : rows[0].GetProperty("data").GetProperty("amt").GetRawText();
    }

    private async Task<string> CreateTableAsync()
    {
        var table = $"decw_{Guid.NewGuid():N}"[..30];
        var created = await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns =
            [
                new CreateColumnApiRequest { Name = "code", Type = "text", Nullable = false, Unique = true },
                new CreateColumnApiRequest { Name = "amt", Type = "decimal", Nullable = true },
            ],
        }, Ct);
        created.EnsureSuccessStatusCode();
        return table;
    }

    /// <summary>A GraphQL request whose variables are the JSON text given, so a number in them stays as written.</summary>
    private static string WithVariables(string query, string variables) =>
        $$"""{"query":{{JsonSerializer.Serialize(query)}},"variables":{{variables}} }""";

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static string Trim(string said) => said.Length <= 300 ? said : said[..300] + "…";
}
