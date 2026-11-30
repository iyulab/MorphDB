using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using MorphDB.Service.Controllers;
using MorphDB.Service.Models.Api;
using MorphDB.Service.Security;
using MorphDB.Tests.Fixtures;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// A table with no row-level security policy is closed to a person's token through every door that
/// reads or writes its rows: the token reads no row and writes none, where a secret reads and
/// writes the table as it always did. One policy on the table opens it to a token as far as the
/// policy admits.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class TokenTableWithNoPolicyContractTests
{
    private const string MasterSecret = "mdb_nopolicy_test_master_secret";
    private const string Issuer = "https://issuer.example.test/realm";
    private const string Audience = "morphdb";

    private static readonly RsaSecurityKey SigningKey = new(RSA.Create(2048)) { KeyId = "no-policy-issuer-key" };
    private static readonly string[] Everyone = ["alice", "alice", "bob"];
    private static readonly string[] AlicesRows = ["alice", "alice"];

    private readonly ApiIntegrationFixture _fixture;

    public TokenTableWithNoPolicyContractTests(ApiIntegrationFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TokenOptions Tokens => new() { Issuer = Issuer, Audience = Audience };

    private static string Token(string subject) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            Claims = new Dictionary<string, object> { [JwtRegisteredClaimNames.Sub] = subject },
            IssuedAt = DateTime.UtcNow.AddMinutes(-10),
            NotBefore = DateTime.UtcNow.AddMinutes(-10),
            Expires = DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.RsaSha256),
        });

    private HttpClient As(string bearer)
    {
        var client = _fixture.Api.WithMcp(MasterSecret, Tokens, SigningKey).CreateClient();
        client.DefaultRequestHeaders.Add("X-Project-Id", _fixture.Api.ProjectId.ToString());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return client;
    }

    private async Task<McpClient> McpAs(string bearer)
    {
        var http = _fixture.Api.WithMcp(MasterSecret, Tokens, SigningKey).CreateClient();
        return await McpClient.CreateAsync(
            new HttpClientTransport(
                new HttpClientTransportOptions
                {
                    Endpoint = new Uri(http.BaseAddress!, "/mcp"),
                    TransportMode = HttpTransportMode.StreamableHttp,
                    AdditionalHeaders = new Dictionary<string, string>
                    {
                        ["Authorization"] = $"Bearer {bearer}",
                        ["X-Project-Id"] = _fixture.Api.ProjectId.ToString(),
                    },
                },
                http,
                ownsHttpClient: true),
            cancellationToken: Ct);
    }

    private async Task<string> IssueSecretAsync(HttpClient master)
    {
        var response = await master.PostAsJsonAsync("/api/security/secrets",
            new IssueSecretApiRequest { Name = $"reader-{Guid.NewGuid():N}", Role = "reader" }, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<IssuedSecretResponse>(Ct))!.Secret;
    }

    /// <summary>A table of three rows — two of alice's, one of bob's — with no policy, and a view over it.</summary>
    private async Task<(HttpClient Master, string Table, string View)> TableWithNoPolicyAsync()
    {
        var master = As(MasterSecret);
        var table = $"tok_nopol_{Guid.NewGuid():N}"[..28];
        (await master.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns =
            [
                new CreateColumnApiRequest { Name = "owner", Type = "text", Nullable = false },
                new CreateColumnApiRequest { Name = "note", Type = "text", Nullable = true },
            ],
        }, Ct)).EnsureSuccessStatusCode();
        foreach (var owner in Everyone)
        {
            (await master.PostAsJsonAsync($"/api/data/{table}", new Dictionary<string, object?> { ["owner"] = owner }, Ct)).EnsureSuccessStatusCode();
        }

        var view = $"{table}_v";
        (await master.PostAsJsonAsync("/api/views", new CreateViewApiRequest
        {
            Name = view,
            BaseTable = table,
            Columns = [new ViewColumnApiSpec { Source = "owner", Alias = "owner" }],
        }, Ct)).EnsureSuccessStatusCode();
        return (master, table, view);
    }

    private static string EntitySet(string table) =>
        string.Concat(table.Split('_').Select(p => p.Length > 0 ? char.ToUpperInvariant(p[0]) + p[1..].ToLowerInvariant() : p));

    private delegate Task<string[]> ReadDoor(string bearer, string table, string view);

    private IEnumerable<(string Name, ReadDoor Read)> ReadDoors() =>
    [
        ("rest", async (bearer, table, _) =>
        {
            using var doc = JsonDocument.Parse(await As(bearer).GetStringAsync($"/api/data/{table}", Ct));
            return Owners(doc.RootElement.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("data")));
        }),
        ("odata", async (bearer, table, _) =>
        {
            using var doc = JsonDocument.Parse(await As(bearer).GetStringAsync($"/odata/{EntitySet(table)}", Ct));
            return Owners(doc.RootElement.GetProperty("value").EnumerateArray());
        }),
        ("graphql", async (bearer, table, _) =>
        {
            var response = await As(bearer).PostAsJsonAsync("/graphql", new
            {
                query = "query($table: String!) { records(table: $table, first: 50) { edges { node { data } } } }",
                variables = new { table },
            }, Ct);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
            doc.RootElement.TryGetProperty("errors", out var errors).Should().BeFalse(errors.ToString());
            return Owners(doc.RootElement.GetProperty("data").GetProperty("records").GetProperty("edges").EnumerateArray()
                .Select(e => e.GetProperty("node").GetProperty("data")));
        }),
        ("mcp query_records", async (bearer, table, _) =>
        {
            await using var client = await McpAs(bearer);
            var result = await client.CallToolAsync("query_records", new Dictionary<string, object?> { ["table"] = table }, cancellationToken: Ct);
            result.IsError.Should().NotBe(true, string.Join(" ", result.Content.OfType<TextContentBlock>().Select(c => c.Text)));
            return Owners(result.StructuredContent!.Value.GetProperty("rows").EnumerateArray());
        }),
        ("view", async (bearer, _, view) =>
        {
            using var doc = JsonDocument.Parse(await As(bearer).GetStringAsync($"/api/views/{view}/data", Ct));
            return Owners(doc.RootElement.GetProperty("data").EnumerateArray());
        }),
    ];

    private static string[] Owners(IEnumerable<JsonElement> rows) =>
        [.. rows.Select(r => r.GetProperty("owner").GetString()!).Order()];

    [Fact]
    public async Task A_token_reads_no_row_of_a_table_with_no_policy_through_any_door_and_a_secret_reads_them_all()
    {
        var (master, table, view) = await TableWithNoPolicyAsync();
        var issued = await IssueSecretAsync(master);

        foreach (var (door, read) in ReadDoors())
        {
            (await read(Token("alice"), table, view)).Should().BeEmpty($"{door}: a token reads no row of a table with no policy");
            (await read(MasterSecret, table, view)).Should().Equal(Everyone, $"{door}: the master secret reads the table as before");
            (await read(issued, table, view)).Should().Equal(Everyone, $"{door}: an issued secret reads the table as before");
        }
    }

    [Fact]
    public async Task One_policy_on_the_table_shows_a_token_the_rows_the_policy_admits_through_every_door()
    {
        var (master, table, view) = await TableWithNoPolicyAsync();
        (await master.PostAsJsonAsync("/api/security/policies",
            new { name = "own_rows", tableName = table, policyType = "Select", expression = "owner = {{user_id}}" }, Ct)).EnsureSuccessStatusCode();

        foreach (var (door, read) in ReadDoors())
        {
            (await read(Token("alice"), table, view)).Should().Equal(AlicesRows, door);
            (await read(Token("carol"), table, view)).Should().BeEmpty(door);
            (await read(MasterSecret, table, view)).Should().Equal(Everyone, door);
        }
    }

    [Fact]
    public async Task A_token_writes_nothing_to_a_table_with_no_policy_and_a_secret_writes_as_before()
    {
        var (master, table, view) = await TableWithNoPolicyAsync();
        var token = As(Token("alice"));
        using var rows = JsonDocument.Parse(await master.GetStringAsync($"/api/data/{table}?filter=owner:eq:bob", Ct));
        var bobs = rows.RootElement.GetProperty("data")[0].GetProperty("data").GetProperty("_id").GetGuid();

        // An insert is a row the table's own policy does not admit: refused, and said why.
        var insert = await token.PostAsJsonAsync($"/api/data/{table}", new Dictionary<string, object?> { ["owner"] = "alice" }, Ct);
        insert.StatusCode.Should().Be(HttpStatusCode.Forbidden, await insert.Content.ReadAsStringAsync(Ct));
        var refusal = await insert.Content.ReadFromJsonAsync<ErrorResponse>(Ct);
        refusal!.Code.Should().Be("FORBIDDEN");
        refusal.Message.Should().Contain(table).And.Contain("no row-level security policy").And.Contain("token");

        // A row the token cannot read is not there for it to change or delete.
        var patch = await token.PatchAsJsonAsync($"/api/data/{table}/{bobs}", new { note = "changed" }, Ct);
        patch.StatusCode.Should().Be(HttpStatusCode.NotFound, await patch.Content.ReadAsStringAsync(Ct));
        var delete = await token.DeleteAsync($"/api/data/{table}/{bobs}", Ct);
        delete.StatusCode.Should().Be(HttpStatusCode.NotFound, await delete.Content.ReadAsStringAsync(Ct));

        using var after = JsonDocument.Parse(await master.GetStringAsync($"/api/data/{table}", Ct));
        var stored = after.RootElement.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("data")).ToList();
        Owners(stored).Should().Equal(Everyone, "nothing the token sent was written");
        stored.Should().OnlyContain(r => r.GetProperty("note").ValueKind == JsonValueKind.Null);

        var issued = As(await IssueSecretAsync(master));
        (await issued.PostAsJsonAsync($"/api/data/{table}", new Dictionary<string, object?> { ["owner"] = "dave" }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await issued.PatchAsJsonAsync($"/api/data/{table}/{bobs}", new { note = "changed" }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await issued.DeleteAsync($"/api/data/{table}/{bobs}", Ct)).IsSuccessStatusCode.Should().BeTrue();
    }

    /// <summary>
    /// What a token may do beside reading and writing rows is unchanged: the table and its columns
    /// are described to it, and the schema and policy routes answer it as they did — the policy that
    /// opens the table among them.
    /// </summary>
    [Fact]
    public async Task What_a_token_may_do_beside_reading_and_writing_rows_is_unchanged()
    {
        var (_, table, view) = await TableWithNoPolicyAsync();
        var token = As(Token("alice"));

        var described = await token.GetAsync($"/api/schema/tables/{table}", Ct);
        described.StatusCode.Should().Be(HttpStatusCode.OK, await described.Content.ReadAsStringAsync(Ct));
        (await described.Content.ReadAsStringAsync(Ct)).Should().Contain("owner");

        var column = await token.PostAsJsonAsync($"/api/schema/tables/{table}/columns",
            new CreateColumnApiRequest { Name = "added_by_token", Type = "text", Nullable = true }, Ct);
        column.IsSuccessStatusCode.Should().BeTrue(await column.Content.ReadAsStringAsync(Ct));

        var policy = await token.PostAsJsonAsync("/api/security/policies",
            new { name = "own_rows", tableName = table, policyType = "Select", expression = "owner = {{user_id}}" }, Ct);
        policy.StatusCode.Should().Be(HttpStatusCode.Created, await policy.Content.ReadAsStringAsync(Ct));

        foreach (var (door, read) in ReadDoors())
        {
            (await read(Token("alice"), table, view)).Should().Equal(AlicesRows, door);
        }
    }
}
