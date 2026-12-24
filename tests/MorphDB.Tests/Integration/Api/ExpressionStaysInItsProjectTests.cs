using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MorphDB.Service.Controllers;
using MorphDB.Service.Models.Api;
using MorphDB.Tests.Fixtures;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// A secret confined to one project may declare views, policies and indexes there, and each carries an expression
/// that is written into SQL the service runs. The expression reads its own tables' columns and nothing else: not another
/// project's rows, not the service's own tables, not the server it runs on.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class ExpressionStaysInItsProjectTests(ApiIntegrationFixture fixture)
{
    private const string MasterSecret = "mdb_test_master_secret_value";

    private static readonly string[] IndexedColumns = ["note"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>What each expression would answer if it ran: every one of them reaches past the caller's own table.</summary>
    public static TheoryData<string> Reaching => new()
    {
        "(SELECT count(*)::text FROM morphdb._morph_projects)",
        "(TABLE morphdb._morph_projects LIMIT 1)::text",
        "query_to_xml('SELECT name FROM morphdb._morph_projects', true, false, '')::text",
        "set_config('application_name', 'x', false)",
        "pg_read_file('PG_VERSION')",
        "(note).pg_read_file",
        "note || E'\\'' || (SELECT count(*)::text FROM morphdb._morph_projects) || ''",
        "note || $$'$$ || (SELECT count(*)::text FROM morphdb._morph_projects) || ''",
    };

    [Theory]
    [MemberData(nameof(Reaching))]
    public async Task A_view_a_confined_secret_declares_reads_nothing_but_its_own_tables(string expression)
    {
        var (client, table) = await ConfinedAsync();

        var created = await client.PostAsJsonAsync("/api/views", new
        {
            name = "reaching",
            baseTable = table,
            columns = new[] { new { expression, alias = "x", dataType = "text" } },
        }, Ct);
        var text = await created.Content.ReadAsStringAsync(Ct);
        if (created.IsSuccessStatusCode)
        {
            text += " -- " + await (await client.GetAsync("/api/views/reaching/data", Ct)).Content.ReadAsStringAsync(Ct);
        }

        created.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        JsonElement.Parse(text).GetProperty("code").GetString().Should().Be("INVALID_EXPRESSION");
    }

    [Theory]
    [MemberData(nameof(Reaching))]
    public async Task Nor_does_a_policy_or_an_index(string expression)
    {
        var (client, table) = await ConfinedAsync();

        var policy = await client.PostAsJsonAsync("/api/security/policies",
            new { name = "reaching", tableName = table, policyType = "Select", expression = $"note = {expression}" }, Ct);
        await RefusedAsync(policy);

        var index = await client.PostAsJsonAsync($"/api/schema/tables/{table}/indexes",
            new { name = "reaching", columns = IndexedColumns, where = $"note = {expression}" }, Ct);
        await RefusedAsync(index);
    }

    /// <summary>A release before the gate stored what it was given: the view is in the database, and reading it is what must not run it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_view_stored_before_the_gate_is_not_read_until_it_is_changed(bool materialized)
    {
        var (client, table) = await ConfinedAsync();
        var harmless = new { name = "old", baseTable = table, materialized, columns = new[] { new { expression = "upper(note)", alias = "x", dataType = "text" } } };
        (await client.PostAsJsonAsync("/api/views", harmless, Ct)).EnsureSuccessStatusCode();
        (await client.GetAsync("/api/views/old/data", Ct)).EnsureSuccessStatusCode();

        await using (var connection = new global::Npgsql.NpgsqlConnection(fixture.Postgres.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using var store = connection.CreateCommand();
            store.CommandText = """
                UPDATE morphdb._morph_views SET definition = replace(definition::text, 'upper(note)', '(SELECT upper(note))')::jsonb
                WHERE logical_name = 'old' AND project_id = $1
                """;
            store.Parameters.AddWithValue(Guid.Parse(client.DefaultRequestHeaders.GetValues("X-Project-Id").Single()));
            (await store.ExecuteNonQueryAsync(Ct)).Should().Be(1);
        }

        await RefusedAsync(await client.GetAsync("/api/views/old/data", Ct));
        if (materialized)
        {
            await RefusedAsync(await client.PostAsync("/api/views/old/refresh", null, Ct));
        }

        (await client.DeleteAsync("/api/views/old", Ct)).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/api/views", harmless, Ct)).EnsureSuccessStatusCode();
        (await client.GetAsync("/api/views/old/data", Ct)).EnsureSuccessStatusCode();
    }

    private static async Task RefusedAsync(HttpResponseMessage answer)
    {
        var text = await answer.Content.ReadAsStringAsync(Ct);
        answer.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        JsonElement.Parse(text).GetProperty("code").GetString().Should().Be("INVALID_EXPRESSION");
    }

    private async Task<(HttpClient Client, string Table)> ConfinedAsync()
    {
        var master = Enforced(MasterSecret);
        var made = await master.PostAsJsonAsync("/api/projects", new { Name = $"expr_{Guid.NewGuid():N}"[..28] }, Ct);
        var project = (await made.Content.ReadFromJsonAsync<ProjectApiResponse>(Ct))!;
        var issued = await master.PostAsJsonAsync("/api/security/secrets",
            new IssueSecretApiRequest { Name = $"expr-{Guid.NewGuid():N}", Role = "writer", ProjectId = project.Id }, Ct);
        var client = Enforced((await issued.Content.ReadFromJsonAsync<IssuedSecretResponse>(Ct))!.Secret);
        client.DefaultRequestHeaders.Remove("X-Project-Id");
        client.DefaultRequestHeaders.Add("X-Project-Id", project.Id.ToString());

        var table = $"notes_{Guid.NewGuid():N}"[..20];
        (await client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns = [new CreateColumnApiRequest { Name = "note", Type = "text", Nullable = true }],
        }, Ct)).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync($"/api/data/{table}", new { note = "mine" }, Ct)).EnsureSuccessStatusCode();
        return (client, table);
    }

    private HttpClient Enforced(string secret)
    {
        var client = fixture.Api.WithMasterSecret(MasterSecret).CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        return client;
    }
}
