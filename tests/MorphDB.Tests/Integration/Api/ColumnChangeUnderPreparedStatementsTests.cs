using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MorphDB.Service.Models.Api;
using MorphDB.Tests.Fixtures;
using Npgsql;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// A connection keeps its most used statements prepared, each planned against a table's columns as they
/// were, and PostgreSQL refuses to run one whose result has changed shape since ("cached plan must not
/// change result type"). Forgetting the pool's statements when a definition changes does not reach a
/// statement already on its way, nor an instance that has not heard of the change yet — so no door may
/// answer that refusal to its caller. Here the table changes behind the service's back, which is what
/// another instance's change looks like until the notification arrives. Every door listed here answered
/// that refusal before statements were sent again: REST and OData `500`, the transaction door `400`, and
/// GraphQL, the batch doors and seed a `200` around it.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class ColumnChangeUnderPreparedStatementsTests(ApiIntegrationFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [Fact]
    public async Task A_table_changed_behind_a_prepared_statement_fails_no_door()
    {
        // The service's own pool settings, with a statement prepared from its second use.
        await using var host = fixture.Api.Derive(services =>
        {
            var builder = new NpgsqlDataSourceBuilder(new NpgsqlConnectionStringBuilder(fixture.Postgres.ConnectionString)
            {
                MaxAutoPrepare = 20,
                AutoPrepareMinUsages = 2,
            }.ConnectionString);
            builder.EnableDynamicJson();
            services.RemoveAll<NpgsqlDataSource>();
            services.AddSingleton(builder.Build());
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Project-Id", fixture.Api.ProjectId.ToString());

        var table = $"plan_{Guid.NewGuid():N}"[..30];
        var created = await client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns = [new CreateColumnApiRequest { Name = "code", Type = "text", Nullable = false, Unique = true }, new CreateColumnApiRequest { Name = "qty", Type = "integer" }, new CreateColumnApiRequest { Name = "parent", Type = "uuid" }],
        }, Ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var tableId = JsonElement.Parse(await created.Content.ReadAsStringAsync(Ct)).GetProperty("id").GetGuid();
        var kept = await client.PostAsJsonAsync($"/api/data/{table}", new { code = "kept", qty = 1 }, Ct);
        var id = JsonElement.Parse(await kept.Content.ReadAsStringAsync(Ct)).GetProperty("id").GetGuid();
        var set = string.Concat(table.Split('_').Select(p => p.Length > 0 ? char.ToUpperInvariant(p[0]) + p[1..].ToLowerInvariant() : p));
        const string mutation = "mutation($table: String!, $data: Any!) { createRecord(table: $table, data: $data) { success error errorCode } }";
        const string query = "query($table: String!) { records(table: $table, first: 5) { edges { node { id data } } } }";

        string Row(string door, int n) => "{\"code\":\"" + door + n + "\",\"qty\":" + n + "}";
        string Operations(string door, int n) => "{\"operations\":[{\"method\":\"INSERT\",\"table\":\"" + table + "\",\"data\":" + Row(door, n) + "}]}";

        var doors = new (string Name, Func<int, Task<HttpResponseMessage>> Send)[]
        {
            ("read one", _ => client.GetAsync($"/api/data/{table}/{id}", Ct)),
            ("list", _ => client.GetAsync($"/api/data/{table}?pageSize=5", Ct)),
            ("query", _ => client.PostAsync($"/api/data/{table}/query", Json("{\"filter\":{\"$type\":\"condition\",\"column\":\"qty\",\"operator\":\"gte\",\"value\":0}}"), Ct)),
            ("aggregate", _ => client.PostAsync($"/api/data/{table}/aggregate", Json("{\"aggregations\":[{\"function\":\"sum\",\"column\":\"qty\",\"alias\":\"total\"}],\"groupBy\":[\"code\"]}"), Ct)),
            ("subtree", _ => client.GetAsync($"/api/hierarchy/{table}/{id}/subtree?parentColumn=parent", Ct)),
            ("siblings", _ => client.GetAsync($"/api/hierarchy/{table}/{id}/siblings?parentColumn=parent", Ct)),
            ("odata list", _ => client.GetAsync($"/odata/{set}?$top=5", Ct)),
            ("odata read one", _ => client.GetAsync($"/odata/{set}({id})", Ct)),
            ("graphql read", _ => client.PostAsync("/graphql", Json("{\"query\":\"" + query + "\",\"variables\":{\"table\":\"" + table + "\"}}"), Ct)),
            ("insert", n => client.PostAsync($"/api/data/{table}", Json(Row("ins", n)), Ct)),
            ("update", n => client.PatchAsync($"/api/data/{table}/{id}", Json("{\"qty\":" + n + "}"), Ct)),
            ("batch operations", n => client.PostAsync("/api/batch/data", Json(Operations("ops", n)), Ct)),
            ("batch insert", n => client.PostAsync($"/api/batch/data/{table}/insert", Json("[" + Row("bat", n) + "]"), Ct)),
            ("upsert", n => client.PutAsync($"/api/batch/data/{table}", Json("{\"data\":{\"code\":\"ups\",\"qty\":" + n + "},\"keyColumns\":[\"code\"]}"), Ct)),
            ("seed", n => client.PostAsync($"/api/batch/data/{table}/seed", Json("{\"records\":[{\"code\":\"seed\",\"qty\":" + n + "}],\"keyColumns\":[\"code\"]}"), Ct)),
            ("transaction", n => client.PostAsync("/api/batch/transaction", Json(Operations("txn", n)), Ct)),
            ("odata post", n => client.PostAsync($"/odata/{set}", Json(Row("odp", n)), Ct)),
            ("odata patch", n => client.PatchAsync($"/odata/{set}({id})", Json("{\"qty\":" + n + "}"), Ct)),
            ("odata batch", n => client.PostAsync("/odata/$batch", Json(
                "{\"requests\":[{\"id\":\"a\",\"method\":\"POST\",\"url\":\"" + set + "\",\"body\":" + Row("odb", n) + "}]}"), Ct)),
            ("graphql write", n => client.PostAsync("/graphql", Json("{\"query\":\"" + mutation + "\",\"variables\":{\"table\":\"" + table + "\",\"data\":" + Row("gql", n) + "}}"), Ct)),
        };

        var physical = await PhysicalNameAsync(tableId);
        var qty = await PhysicalColumnAsync(tableId, "qty");

        // What another instance's change does to the table: a column more, a column fewer, a column of another type.
        var behind = new (string Change, Func<Task> Make)[]
        {
            ("a column added", () => ExecuteAsync($"ALTER TABLE {physical} ADD COLUMN behind integer")),
            ("a column dropped", () => ExecuteAsync($"ALTER TABLE {physical} DROP COLUMN behind")),
            ("a column retyped", () => ExecuteAsync($"ALTER TABLE {physical} ALTER COLUMN {qty} TYPE bigint")),
            ("a column retyped back", () => ExecuteAsync($"ALTER TABLE {physical} ALTER COLUMN {qty} TYPE integer")),
        };

        var failures = new List<string>();
        var sent = 0;
        foreach (var (name, send) in doors)
        {
            foreach (var (change, make) in behind)
            {
                // Often enough for every connection the door uses to hold its statements prepared.
                for (var n = 0; n < 20; n++)
                {
                    using var warm = await send(sent++);
                    if (n == 19)
                    {
                        (await AnswerAsync(warm)).Should().BeNull($"{name} answers before the table changes");
                    }
                }

                await make();

                using var response = await send(sent++);
                if (await AnswerAsync(response) is { } failure)
                {
                    failures.Add($"{name}, {change}: {failure}");
                }
            }
        }

        string.Join(Environment.NewLine, failures).Should().BeEmpty("a request sent after the table changed is answered as one sent before it");
    }

    /// <summary>Null when the response says the request was carried out; otherwise what it said instead.</summary>
    private static async Task<string?> AnswerAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        if (!response.IsSuccessStatusCode)
        {
            return $"{(int)response.StatusCode} {body}";
        }

        // Doors that answer 200 around a failure of their own: a batch's counts, a GraphQL error, an OData batch's parts.
        string[] failed = ["\"errors\":[{", "\"errors\":[\"", "\"success\":false", "\"status\":4", "\"status\":5"];
        var counted = body.Contains("\"failureCount\"", StringComparison.Ordinal) && !body.Contains("\"failureCount\":0", StringComparison.Ordinal);
        return counted || failed.Any(sign => body.Contains(sign, StringComparison.Ordinal)) ? body : null;
    }

    private async Task<string> PhysicalNameAsync(Guid tableId)
    {
        await using var connection = new NpgsqlConnection(fixture.Postgres.ConnectionString);
        return await connection.QuerySingleAsync<string>(
            "SELECT physical_name FROM morphdb._morph_tables WHERE table_id = @tableId", new { tableId });
    }

    private async Task<string> PhysicalColumnAsync(Guid tableId, string column)
    {
        await using var connection = new NpgsqlConnection(fixture.Postgres.ConnectionString);
        return await connection.QuerySingleAsync<string>(
            "SELECT physical_name FROM morphdb._morph_columns WHERE table_id = @tableId AND logical_name = @column AND is_active", new { tableId, column });
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(fixture.Postgres.ConnectionString);
        await connection.ExecuteAsync(sql);
    }
}
