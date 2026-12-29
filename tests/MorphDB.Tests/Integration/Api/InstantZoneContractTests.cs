using System.Net.Http.Json;
using System.Text.Json;
using MorphDB.Service.Models.Api;
using MorphDB.Tests.Fixtures;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// An instant written without an offset is UTC on every door, whatever time zone the server is in — the suite's server is
/// in one nine hours away. Written in the server's zone and filtered in UTC, a row could not be found by the text it was
/// written with.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class InstantZoneContractTests
{
    private const string Written = "2026-12-29T03:00:00";

    private static readonly string[] ByCode = ["code"];

    private readonly HttpClient _client;

    public InstantZoneContractTests(ApiIntegrationFixture fixture) => _client = fixture.Api.Client;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object> Row(string code) => new() { ["code"] = code, ["at"] = Written, ["day"] = "2026-12-29", ["clock"] = "03:00:00" };

    [Fact]
    public async Task An_instant_without_an_offset_is_written_and_found_as_utc_by_every_door()
    {
        var table = $"tz_{Guid.NewGuid():N}"[..24];
        (await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns =
            [
                new CreateColumnApiRequest { Name = "code", Type = "text", Nullable = false, Unique = true },
                new CreateColumnApiRequest { Name = "at", Type = "datetime", Nullable = true },
                new CreateColumnApiRequest { Name = "day", Type = "date", Nullable = true },
                new CreateColumnApiRequest { Name = "clock", Type = "time", Nullable = true },
                new CreateColumnApiRequest
                {
                    Name = "hour", Type = "decimal", Nullable = true,
                    Formula = new FormulaConfigApiRequest { Formula = "HOUR({at})", ReturnType = "decimal" },
                },
            ],
        }, Ct)).EnsureSuccessStatusCode();

        (await _client.PostAsJsonAsync($"/api/data/{table}", Row("rest"), Ct)).EnsureSuccessStatusCode();
        (await _client.PostAsJsonAsync($"/api/batch/data/{table}/insert", new[] { Row("batch 1"), Row("batch 2") }, Ct)).EnsureSuccessStatusCode();
        (await _client.PostAsJsonAsync("/api/batch/transaction",
            new { operations = new[] { new { method = "INSERT", table, data = Row("transaction") } } }, Ct)).EnsureSuccessStatusCode();
        (await _client.PutAsJsonAsync($"/api/batch/data/{table}", new { data = Row("upsert"), keyColumns = ByCode }, Ct)).EnsureSuccessStatusCode();
        var graphql = await (await _client.PostAsJsonAsync("/graphql", new
        {
            query = "mutation($table: String!, $data: Any!) { createRecord(table: $table, data: $data) { success error } }",
            variables = new { table, data = Row("graphql") },
        }, Ct)).Content.ReadAsStringAsync(Ct);
        graphql.Should().Contain("\"success\":true");

        using var found = JsonDocument.Parse(await _client.GetStringAsync($"/api/data/{table}?filter=at:eq:{Written}", Ct));
        var rows = found.RootElement.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("data")).ToList();

        rows.Select(r => r.GetProperty("code").GetString()).Should().BeEquivalentTo("rest", "batch 1", "batch 2", "transaction", "upsert", "graphql");
        rows.Should().OnlyContain(r => r.GetProperty("at").GetDateTimeOffset() == new DateTimeOffset(2026, 12, 29, 3, 0, 0, TimeSpan.Zero));
        rows.Should().OnlyContain(r => r.GetProperty("hour").GetDecimal() == 3, "a formula takes the hour in UTC too");
        rows.Should().OnlyContain(r => r.GetProperty("day").GetString()!.StartsWith("2026-12-29", StringComparison.Ordinal));
        rows.Should().OnlyContain(r => r.GetProperty("clock").GetString()!.StartsWith("03:00", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_default_is_the_instant_the_day_and_the_time_it_is_written_as()
    {
        var table = $"td_{Guid.NewGuid():N}"[..24];
        (await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns =
            [
                new CreateColumnApiRequest { Name = "code", Type = "text", Nullable = true },
                new CreateColumnApiRequest { Name = "at", Type = "datetime", Nullable = true, Default = Written },
                new CreateColumnApiRequest { Name = "zoned", Type = "datetime", Nullable = true, Default = "2026-12-29T03:00:00+09:00" },
                new CreateColumnApiRequest { Name = "day", Type = "date", Nullable = true, Default = "2026-12-29" },
                new CreateColumnApiRequest { Name = "clock", Type = "time", Nullable = true, Default = "03:00:00" },
            ],
        }, Ct)).EnsureSuccessStatusCode();

        var response = await _client.PostAsJsonAsync($"/api/data/{table}", new { code = "a" }, Ct);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync(Ct));

        using var read = JsonDocument.Parse(await _client.GetStringAsync($"/api/data/{table}", Ct));
        var row = read.RootElement.GetProperty("data")[0].GetProperty("data");
        row.GetProperty("at").GetDateTimeOffset().Should().Be(new DateTimeOffset(2026, 12, 29, 3, 0, 0, TimeSpan.Zero));
        row.GetProperty("zoned").GetDateTimeOffset().Should().Be(new DateTimeOffset(2026, 12, 28, 18, 0, 0, TimeSpan.Zero));
        row.GetProperty("day").GetString().Should().StartWith("2026-12-29");
        row.GetProperty("clock").GetString().Should().StartWith("03:00");
    }

    [Fact]
    public async Task An_instant_written_to_a_date_or_a_time_is_its_utc_day_and_time()
    {
        var table = $"to_{Guid.NewGuid():N}"[..24];
        (await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns =
            [
                new CreateColumnApiRequest { Name = "day", Type = "date", Nullable = true },
                new CreateColumnApiRequest { Name = "clock", Type = "time", Nullable = true },
            ],
        }, Ct)).EnsureSuccessStatusCode();
        const string late = "2026-12-29T20:00:00Z";
        (await _client.PostAsJsonAsync($"/api/data/{table}", new { day = late, clock = late }, Ct)).EnsureSuccessStatusCode();

        using var read = JsonDocument.Parse(await _client.GetStringAsync($"/api/data/{table}", Ct));
        var row = read.RootElement.GetProperty("data")[0].GetProperty("data");
        row.GetProperty("day").GetString().Should().StartWith("2026-12-29");
        row.GetProperty("clock").GetString().Should().StartWith("20:00");
    }
}
