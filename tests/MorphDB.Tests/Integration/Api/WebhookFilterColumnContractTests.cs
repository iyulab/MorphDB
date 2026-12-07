using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using MorphDB.Core.Abstractions;
using MorphDB.Core.Models;
using MorphDB.Service.Models.Api;
using MorphDB.Tests.Fixtures;
using Npgsql;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// A webhook <c>filter</c> names the columns it compares by their logical names, and a row without a key the filter
/// names never matches. A rename that left a filter naming the old name would leave the webhook never delivered, with no
/// error, and a delete would do the same. So a rename rewrites the key of every filter of the table that names the
/// column — paused webhooks included — and a delete is refused while a filter names the column.
/// <para>
/// The API test host does not run the sender, so a delivery is read where it waits to be sent: the queued delivery.
/// </para>
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class WebhookFilterColumnContractTests
{
    private readonly ApiIntegrationFixture _fixture;
    private readonly HttpClient _client;

    public WebhookFilterColumnContractTests(ApiIntegrationFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Api.Client;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Renaming_a_column_a_filter_names_keeps_the_webhook_delivered_under_the_new_name()
    {
        var table = await CreateTableAsync("hookren");
        var hook = await RegisterAsync(table, """{"status": "open", "note": "x"}""");

        var renamed = await PatchAsync(table, "status", "state");
        renamed.StatusCode.Should().Be(HttpStatusCode.OK, await renamed.Content.ReadAsStringAsync(Ct));

        (await FilterOfAsync(hook)).Should().Be("""{"note":"x","state":"open"}""", "only the key that names the column changes");

        (await _client.PostAsJsonAsync($"/api/data/{table}", new { state = "open", note = "x" }, Ct)).EnsureSuccessStatusCode();
        await WaitForDeliveryAsync(hook);
    }

    [Fact]
    public async Task Renaming_through_the_schema_manager_rewrites_the_filter_of_a_paused_webhook_as_well()
    {
        var table = await CreateTableAsync("hookmgr");
        var hook = await RegisterAsync(table, """{"status": "open"}""");
        (await _client.PatchAsJsonAsync($"/api/webhooks/{hook}", new { isActive = false }, Ct)).EnsureSuccessStatusCode();

        using (var scope = _fixture.Api.Services.CreateScope())
        {
            var schema = scope.ServiceProvider.GetRequiredService<ISchemaManager>();
            var metadata = (await schema.GetTableAsync(_fixture.Api.ProjectId, table, Ct))!;
            await schema.RenameColumnAsync(new RenameColumnRequest
            {
                ColumnId = metadata.Columns.Single(c => c.LogicalName == "status").ColumnId,
                NewLogicalName = "state",
                ExpectedVersion = metadata.SchemaVersion,
            }, Ct);
        }

        (await FilterOfAsync(hook)).Should().Be("""{"state":"open"}""");
    }

    [Fact]
    public async Task A_rename_to_a_name_the_filter_already_names_is_refused()
    {
        var table = await CreateTableAsync("hookdup");
        var name = $"hookdup_{Guid.NewGuid():N}"[..30];
        var hook = await RegisterAsync(table, """{"status": "open"}""", name);

        // A filter with a key that is no column is refused today; an earlier version stored one.
        await using (var connection = new NpgsqlConnection(_fixture.Postgres.ConnectionString))
        {
            (await connection.ExecuteAsync(
                """UPDATE morphdb._morph_webhooks SET filter = '{"status": "open", "state": "x"}' WHERE webhook_id = @hook""", new { hook })).Should().Be(1);
        }

        var refused = await PatchAsync(table, "status", "state");
        var text = await refused.Content.ReadAsStringAsync(Ct);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        JsonElement.Parse(text).GetProperty("code").GetString().Should().Be("COLUMN_USED_BY_WEBHOOK");
        (await FilterOfAsync(hook)).Should().Be("""{"state":"x","status":"open"}""", "a refused rename changes nothing");
    }

    [Fact]
    public async Task Deleting_a_column_a_filter_names_is_refused_naming_the_webhook()
    {
        var table = await CreateTableAsync("hookdel");
        var name = $"hookdel_{Guid.NewGuid():N}"[..30];
        var hook = await RegisterAsync(table, """{"status": "open"}""", name);

        var refused = await _client.DeleteAsync($"/api/schema/tables/{table}/columns/status", Ct);
        var text = await refused.Content.ReadAsStringAsync(Ct);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        var error = JsonElement.Parse(text);
        error.GetProperty("code").GetString().Should().Be("COLUMN_USED_BY_WEBHOOK");
        error.GetProperty("message").GetString().Should().Contain(name);
        PhysicalNameGuard.FindPhysicalNames(text).Should().BeEmpty("the refusal must not carry a physical name");

        (await _client.DeleteAsync($"/api/schema/tables/{table}/columns/note", Ct)).StatusCode
            .Should().Be(HttpStatusCode.NoContent, "a column no filter names can be deleted");

        (await _client.PatchAsJsonAsync($"/api/webhooks/{hook}", new { filter = new { } }, Ct)).EnsureSuccessStatusCode();
        (await _client.DeleteAsync($"/api/schema/tables/{table}/columns/status", Ct)).StatusCode
            .Should().Be(HttpStatusCode.NoContent, "once the filter no longer names it");
    }

    /// <summary>A row without a key its filter names never matches, so a misspelt key is refused rather than never delivered.</summary>
    [Theory]
    [InlineData("statsu")]
    [InlineData("Status")]
    [InlineData("project_id")]
    public async Task A_filter_key_that_is_no_column_is_refused_when_registered_and_when_changed(string key)
    {
        var table = await CreateTableAsync("hookkey");
        async Task ShouldBeRefusedAsync(HttpResponseMessage response)
        {
            var text = await response.Content.ReadAsStringAsync(Ct);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
            var error = JsonElement.Parse(text);
            error.GetProperty("code").GetString().Should().Be("INVALID_WEBHOOK_FILTER");
            error.GetProperty("message").GetString().Should().Contain($"'{key}'").And.NotContain("'note'");
        }

        var filter = new Dictionary<string, object?> { ["note"] = "n", [key] = "open" };
        await ShouldBeRefusedAsync(await _client.PostAsJsonAsync(
            "/api/webhooks", new { name = "hookkey", table, url = "https://example.invalid/webhook", filter }, Ct));

        var hook = await RegisterAsync(table, """{"status":"open","_version":1}""");
        await ShouldBeRefusedAsync(await _client.PatchAsJsonAsync($"/api/webhooks/{hook}", new { filter }, Ct));
        (await FilterOfAsync(hook)).Should().Contain("status");
        (await _client.PatchAsJsonAsync($"/api/webhooks/{hook}", new { filter = new { note = "n" } }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<string> CreateTableAsync(string prefix)
    {
        var table = $"{prefix}_{Guid.NewGuid():N}"[..24];
        var response = await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns =
            [
                new CreateColumnApiRequest { Name = "status", Type = "text", Nullable = true },
                new CreateColumnApiRequest { Name = "note", Type = "text", Nullable = true },
            ],
        }, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return table;
    }

    private async Task<Guid> RegisterAsync(string table, string filter, string? name = null)
    {
        var registered = await _client.PostAsJsonAsync("/api/webhooks", new CreateWebhookApiRequest
        {
            Name = name ?? $"hookcol_{Guid.NewGuid():N}"[..30],
            Table = table,
            Url = "https://example.invalid/webhook",
            Events = ["insert", "update"],
            Filter = JsonDocument.Parse(filter),
        }, Ct);
        registered.StatusCode.Should().Be(HttpStatusCode.Created, await registered.Content.ReadAsStringAsync(Ct));
        return (await registered.Content.ReadFromJsonAsync<WebhookApiResponse>(Ct))!.Id;
    }

    private async Task<HttpResponseMessage> PatchAsync(string table, string column, string name)
    {
        var current = await _client.GetFromJsonAsync<JsonElement>($"/api/schema/tables/{table}", Ct);
        return await _client.PatchAsJsonAsync(
            $"/api/schema/tables/{table}/columns/{column}",
            new UpdateColumnApiRequest { Name = name, Version = current.GetProperty("version").GetInt32() },
            Ct);
    }

    private async Task<string> FilterOfAsync(Guid hook)
    {
        var webhook = await _client.GetFromJsonAsync<JsonElement>($"/api/webhooks/{hook}", Ct);
        var filter = webhook.GetProperty("filter");
        // Key order is the store's to choose; compare in a fixed order.
        return JsonSerializer.Serialize(filter.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToDictionary(p => p.Name, p => p.Value));
    }

    private async Task WaitForDeliveryAsync(Guid hook)
    {
        var manager = _fixture.Api.Services.GetRequiredService<IWebhookManager>();
        var until = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < until)
        {
            if ((await manager.GetPendingDeliveriesAsync(200, Ct)).Any(d => d.WebhookId == hook))
                return;
            await Task.Delay(100, Ct);
        }

        throw new TimeoutException("No delivery was queued for the webhook in 30 seconds.");
    }
}
