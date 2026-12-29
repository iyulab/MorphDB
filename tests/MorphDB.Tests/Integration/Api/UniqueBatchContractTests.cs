using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MorphDB.Service.Models.Api;
using MorphDB.Tests.Fixtures;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// A batch into a table with a unique column is written without looking each value up first; one that is refused still
/// names the row and the value, and leaves nothing — the first wrong row in order, whatever is wrong with it.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class UniqueBatchContractTests
{
    private readonly HttpClient _client;

    public UniqueBatchContractTests(ApiIntegrationFixture fixture) => _client = fixture.Api.Client;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    // A value a stored row has, one an earlier row of the batch has, and a row before or after them that is wrong otherwise.
    [InlineData(7, "stored", -1, "[7].code")]
    [InlineData(7, "k2", -1, "[7].code")]
    [InlineData(7, "stored", 4, "[4].qty")]
    [InlineData(4, "stored", 7, "[4].code")]
    public async Task A_refused_batch_names_the_first_wrong_row_and_leaves_nothing(int duplicateAt, string duplicate, int negativeAt, string named)
    {
        var table = $"ub_{Guid.NewGuid():N}"[..24];
        (await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns =
            [
                new CreateColumnApiRequest { Name = "code", Type = "text", Nullable = false, Unique = true },
                new CreateColumnApiRequest { Name = "qty", Type = "integer", Nullable = true, Check = "qty >= 0" },
            ],
        }, Ct)).EnsureSuccessStatusCode();
        (await _client.PostAsJsonAsync($"/api/data/{table}", new { code = "stored", qty = 1 }, Ct)).EnsureSuccessStatusCode();

        var records = Enumerable.Range(0, 12).Select(i => new { code = i == duplicateAt ? duplicate : $"k{i}", qty = i == negativeAt ? -1 : i });
        var response = await _client.PostAsJsonAsync($"/api/batch/data/{table}/insert", records, Ct);

        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        text.Should().Contain(named);
        if (named.EndsWith("code", StringComparison.Ordinal))
            text.Should().Contain(duplicate).And.Contain("already exists");

        var rows = JsonElement.Parse(await _client.GetStringAsync($"/api/data/{table}", Ct));
        rows.GetProperty("data").GetArrayLength().Should().Be(1);
    }
}
