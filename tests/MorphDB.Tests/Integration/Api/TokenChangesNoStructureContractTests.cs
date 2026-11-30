using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using MorphDB.Core.Security;
using MorphDB.Service.Controllers;
using MorphDB.Service.Models.Api;
using MorphDB.Service.Security;
using MorphDB.Tests.Fixtures;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// A person's token reads and writes rows; it does not change the structure they live in. Every route
/// of the schema, policy and view controllers that changes something answers a token with <c>403</c>,
/// and leaves what it would have changed as it was — while the same routes answer a secret as they
/// always did, and the reads beside them answer a token.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class TokenChangesNoStructureContractTests
{
    private const string MasterSecret = "mdb_structure_test_master_secret";
    private const string Issuer = "https://issuer.example.test/realm";
    private const string Audience = "morphdb";

    private static readonly RsaSecurityKey SigningKey = new(RSA.Create(2048)) { KeyId = "structure-issuer-key" };
    private static readonly Type[] Managed = [typeof(SchemaController), typeof(SecurityController), typeof(ViewController)];

    private readonly ApiIntegrationFixture _fixture;

    public TokenChangesNoStructureContractTests(ApiIntegrationFixture fixture) => _fixture = fixture;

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

    private sealed record Structure(string Table, string View, Guid Policy, string PolicyExpression);

    /// <summary>A table with a column to change, a policy that shows a person their own rows, and a view over it.</summary>
    private async Task<Structure> StructureAsync(HttpClient secret)
    {
        var table = $"tok_struct_{Guid.NewGuid():N}"[..28];
        (await secret.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns =
            [
                new CreateColumnApiRequest { Name = "owner", Type = "text", Nullable = false },
                new CreateColumnApiRequest { Name = "note", Type = "text", Nullable = true },
            ],
        }, Ct)).EnsureSuccessStatusCode();

        const string expression = "owner = {{user_id}}";
        var created = await secret.PostAsJsonAsync("/api/security/policies", new CreateSecurityPolicyRequest
        {
            Name = "own_rows",
            TableName = table,
            PolicyType = PolicyType.Select,
            Expression = expression,
        }, Ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var policy = (await created.Content.ReadFromJsonAsync<SecurityPolicyResponse>(Ct))!.Id;

        var view = $"{table}_v";
        (await secret.PostAsJsonAsync("/api/views", new CreateViewApiRequest
        {
            Name = view,
            BaseTable = table,
            Columns = [new ViewColumnApiSpec { Source = "owner", Alias = "owner" }],
        }, Ct)).EnsureSuccessStatusCode();
        return new Structure(table, view, policy, expression);
    }

    /// <summary>
    /// Every action of the managed controllers that is not a read, as a request against
    /// <paramref name="structure"/> — taken from the controllers themselves, so an action added
    /// later is asked about without being added here.
    /// </summary>
    private static IEnumerable<(HttpMethod Method, string Path)> RoutesThatChange(Structure structure)
    {
        foreach (var controller in Managed)
        {
            var prefix = controller.GetCustomAttribute<RouteAttribute>()!.Template;
            var name = controller == typeof(ViewController) ? structure.View : structure.Table;
            foreach (var action in controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                foreach (var verb in action.GetCustomAttributes<HttpMethodAttribute>())
                {
                    var method = verb.HttpMethods.Single();
                    if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method))
                    {
                        continue;
                    }

                    var path = $"/{prefix}/{verb.Template}".TrimEnd('/')
                        .Replace("{name}", name, StringComparison.Ordinal)
                        .Replace("{tableName}", structure.Table, StringComparison.Ordinal)
                        .Replace("{columnName}", "note", StringComparison.Ordinal)
                        .Replace("{policyId:guid}", structure.Policy.ToString(), StringComparison.Ordinal)
                        .Replace("{id:guid}", Guid.NewGuid().ToString(), StringComparison.Ordinal);
                    path.Should().NotContain("{", $"{controller.Name}.{action.Name} has a route parameter this test does not fill");
                    yield return (new HttpMethod(method), path);
                }
            }
        }
    }

    [Fact]
    public async Task Every_route_that_changes_structure_refuses_a_token_and_changes_nothing()
    {
        var master = As(MasterSecret);
        var structure = await StructureAsync(master);
        var alice = As(Token("alice"));

        var routes = RoutesThatChange(structure).ToList();
        routes.Should().Contain((HttpMethod.Post, "/api/security/policies"));
        routes.Should().Contain((HttpMethod.Delete, $"/api/security/policies/{structure.Policy}"));
        routes.Should().Contain((HttpMethod.Delete, $"/api/schema/tables/{structure.Table}"));
        routes.Should().Contain((HttpMethod.Delete, $"/api/views/{structure.View}"));

        foreach (var (method, path) in routes)
        {
            // An empty body: the refusal comes before anything about the body is read.
            using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(new { }) };
            var response = await alice.SendAsync(request, Ct);
            var body = await response.Content.ReadAsStringAsync(Ct);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{method} {path} answered {body}");
            body.Should().Contain("FORBIDDEN", $"{method} {path}");
        }

        using var table = JsonDocument.Parse(await master.GetStringAsync($"/api/schema/tables/{structure.Table}", Ct));
        table.RootElement.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString())
            .Should().Contain(["owner", "note"]);
        var policies = await master.GetFromJsonAsync<List<SecurityPolicyResponse>>($"/api/security/policies/{structure.Table}", Ct);
        policies.Should().ContainSingle().Which.Expression.Should().Be(structure.PolicyExpression);
        (await master.GetAsync($"/api/views/{structure.View}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_token_cannot_change_or_remove_the_policy_it_is_held_to()
    {
        var master = As(MasterSecret);
        var structure = await StructureAsync(master);
        foreach (var owner in new[] { "alice", "bob", "bob" })
        {
            (await master.PostAsJsonAsync($"/api/data/{structure.Table}", new Dictionary<string, object?> { ["owner"] = owner }, Ct))
                .EnsureSuccessStatusCode();
        }

        var alice = As(Token("alice"));
        (await RowsAsync(alice, structure.Table)).Should().Be(1);

        var widened = await alice.PatchAsJsonAsync($"/api/security/policies/{structure.Policy}", new { expression = "true" }, Ct);
        widened.StatusCode.Should().Be(HttpStatusCode.Forbidden, await widened.Content.ReadAsStringAsync(Ct));
        (await RowsAsync(alice, structure.Table)).Should().Be(1);

        var removed = await alice.DeleteAsync($"/api/security/policies/{structure.Policy}", Ct);
        removed.StatusCode.Should().Be(HttpStatusCode.Forbidden, await removed.Content.ReadAsStringAsync(Ct));
        (await RowsAsync(alice, structure.Table)).Should().Be(1);
    }

    private static async Task<int> RowsAsync(HttpClient client, string table)
    {
        using var rows = JsonDocument.Parse(await client.GetStringAsync($"/api/data/{table}", Ct));
        return rows.RootElement.GetProperty("data").GetArrayLength();
    }

    [Fact]
    public async Task A_token_cannot_open_a_table_with_no_policy_for_itself()
    {
        var master = As(MasterSecret);
        var table = $"tok_closed_{Guid.NewGuid():N}"[..28];
        (await master.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns = [new CreateColumnApiRequest { Name = "owner", Type = "text", Nullable = false }],
        }, Ct)).EnsureSuccessStatusCode();
        (await master.PostAsJsonAsync($"/api/data/{table}", new Dictionary<string, object?> { ["owner"] = "bob" }, Ct)).EnsureSuccessStatusCode();
        var alice = As(Token("alice"));

        var opened = await alice.PostAsJsonAsync("/api/security/policies", new CreateSecurityPolicyRequest
        {
            Name = "open_to_tokens",
            TableName = table,
            PolicyType = PolicyType.All,
            Expression = "true",
        }, Ct);

        opened.StatusCode.Should().Be(HttpStatusCode.Forbidden, await opened.Content.ReadAsStringAsync(Ct));
        (await RowsAsync(alice, table)).Should().Be(0);
    }

    [Fact]
    public async Task A_token_still_reads_the_structure()
    {
        var structure = await StructureAsync(As(MasterSecret));
        var alice = As(Token("alice"));

        string[] reads =
        [
            "/api/schema/tables",
            $"/api/schema/tables/{structure.Table}",
            $"/api/security/policies/{structure.Table}",
            "/api/views",
            $"/api/views/{structure.View}",
            $"/api/views/{structure.View}/data",
        ];
        foreach (var path in reads)
        {
            var response = await alice.GetAsync(path, Ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK, $"GET {path} answered {await response.Content.ReadAsStringAsync(Ct)}");
        }
    }

    [Fact]
    public async Task An_issued_secret_changes_structure_as_before()
    {
        var master = As(MasterSecret);
        var issued = await master.PostAsJsonAsync("/api/security/secrets",
            new IssueSecretApiRequest { Name = $"builder-{Guid.NewGuid():N}", Role = "builder" }, Ct);
        issued.StatusCode.Should().Be(HttpStatusCode.Created, await issued.Content.ReadAsStringAsync(Ct));
        var secret = As((await issued.Content.ReadFromJsonAsync<IssuedSecretResponse>(Ct))!.Secret);

        var structure = await StructureAsync(secret);

        (await secret.DeleteAsync($"/api/security/policies/{structure.Policy}", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await secret.DeleteAsync($"/api/views/{structure.View}", Ct)).IsSuccessStatusCode.Should().BeTrue();
        (await secret.DeleteAsync($"/api/schema/tables/{structure.Table}", Ct)).IsSuccessStatusCode.Should().BeTrue();
    }
}
