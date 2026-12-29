using System.Net.Http.Json;
using System.Text.Json;
using MorphDB.Service.Models.Api;
using MorphDB.Tests.Fixtures;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// A CHECK over two columns holds when each is changed at the same moment. From <c>lo = 0, hi = 10</c> under
/// <c>hi &gt;= lo</c>, <c>lo = 8</c> and <c>hi = 3</c> are each allowed alone and never both: judged on a row read
/// ahead of the write, both passed and the row was left at <c>lo = 8, hi = 3</c>.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class ConcurrentCheckContractTests
{
    private const int Rows = 30;

    private readonly HttpClient _client;

    public ConcurrentCheckContractTests(ApiIntegrationFixture fixture) => _client = fixture.Api.Client;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] ByCode = ["code"];

    private static readonly string[] EveryRow = ["lo:gte:0"];

    private static Dictionary<string, object> Named(string field, int value, string? code = null)
    {
        var data = new Dictionary<string, object> { [field] = value };
        if (code is not null)
            data["code"] = code;
        return data;
    }

    private Task<HttpResponseMessage> SendAsync(string door, string table, string code, Guid id, string field, int value) => door switch
    {
        "patch" => _client.PatchAsJsonAsync($"/api/data/{table}/{id}", Named(field, value), Ct),
        "filter" => _client.PatchAsJsonAsync($"/api/batch/data/{table}", new { data = Named(field, value), filter = new[] { $"code:eq:{code}" } }, Ct),
        _ => _client.PutAsJsonAsync($"/api/batch/data/{table}", new { data = Named(field, value, code), keyColumns = ByCode }, Ct),
    };

    [Theory]
    [InlineData("patch")]
    [InlineData("filter")]
    [InlineData("upsert")]
    [InlineData("upsert of a new row")]
    public async Task Two_columns_changed_at_once_never_leave_a_row_that_breaks_the_check(string door)
    {
        var table = $"cc_{Guid.NewGuid():N}"[..24];
        (await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns =
            [
                new CreateColumnApiRequest { Name = "code", Type = "text", Nullable = false, Unique = true },
                new CreateColumnApiRequest { Name = "lo", Type = "integer", Nullable = true },
                new CreateColumnApiRequest { Name = "hi", Type = "integer", Nullable = true, Check = "hi >= lo" },
            ],
        }, Ct)).EnsureSuccessStatusCode();

        var ids = Enumerable.Range(0, Rows).Select(_ => Guid.CreateVersion7()).ToList();
        if (door != "upsert of a new row")
        {
            (await _client.PostAsJsonAsync($"/api/batch/data/{table}/insert",
                ids.Select((id, i) => new Dictionary<string, object> { ["_id"] = id, ["code"] = $"k{i}", ["lo"] = 0, ["hi"] = 10 }), Ct)).EnsureSuccessStatusCode();
        }

        for (var i = 0; i < Rows; i++)
        {
            var answers = await Task.WhenAll(
                SendAsync(door, table, $"k{i}", ids[i], "lo", 8),
                SendAsync(door, table, $"k{i}", ids[i], "hi", 3));

            answers.Count(a => a.IsSuccessStatusCode).Should().Be(1, "exactly one of the two changes can hold, whichever is first");
        }

        using var rows = JsonDocument.Parse(await _client.GetStringAsync($"/api/data/{table}?pageSize=100", Ct));
        var stored = rows.RootElement.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("data")).ToList();
        stored.Should().HaveCount(Rows);
        stored.Should().OnlyContain(r => r.GetProperty("lo").ValueKind == JsonValueKind.Null || r.GetProperty("hi").ValueKind == JsonValueKind.Null
            || r.GetProperty("hi").GetInt32() >= r.GetProperty("lo").GetInt32());
    }

    [Fact]
    public async Task An_update_by_filter_that_breaks_the_check_on_one_row_changes_no_row()
    {
        var table = $"cf_{Guid.NewGuid():N}"[..24];
        (await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns =
            [
                new CreateColumnApiRequest { Name = "lo", Type = "integer", Nullable = true },
                new CreateColumnApiRequest { Name = "hi", Type = "integer", Nullable = true, Check = "hi >= lo" },
            ],
        }, Ct)).EnsureSuccessStatusCode();
        (await _client.PostAsJsonAsync($"/api/batch/data/{table}/insert",
            Enumerable.Range(0, 20).Select(i => new { lo = i, hi = 100 }), Ct)).EnsureSuccessStatusCode();

        var refused = await _client.PatchAsJsonAsync($"/api/batch/data/{table}", new { data = new { hi = 15 }, filter = EveryRow }, Ct);
        refused.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);

        using var rows = JsonDocument.Parse(await _client.GetStringAsync($"/api/data/{table}?filter=hi:eq:100&pageSize=100", Ct));
        rows.RootElement.GetProperty("data").GetArrayLength().Should().Be(20);
    }
}
