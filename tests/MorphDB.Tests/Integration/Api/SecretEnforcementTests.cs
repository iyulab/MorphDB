using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using MorphDB.Core.Abstractions;
using MorphDB.Core.Models;
using MorphDB.Core.Security;
using MorphDB.Npgsql.Security;
using MorphDB.Service.Controllers;
using MorphDB.Service.Models.Api;
using MorphDB.Service.Security;
using MorphDB.Tests.Fixtures;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// The detection tests for connection secrets.
/// <para>
/// The previous authentication machinery was removed because it advertised a boundary nothing
/// enforced: a production image had no way to mint a key, so no request was ever actually refused.
/// The condition for bringing the concept back was that turning enforcement off has to turn this
/// file red. Each test below names what it would stop detecting if the corresponding production
/// code were deleted, and the removal was run to confirm it.
/// </para>
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class SecretEnforcementTests
{
    private const string MasterSecret = "mdb_test_master_secret_value";

    private static readonly string[] ExpectedExemptPrefixes = ["/health", "/metrics"];
    private static readonly string[] ReservedRoleAttempts = ["master", "service", "MASTER"];

    private readonly ApiIntegrationFixture _fixture;

    public SecretEnforcementTests(ApiIntegrationFixture fixture)
    {
        _fixture = fixture;
    }

    private HttpClient EnforcedClient(string? secret = null, Guid? projectId = null)
    {
        var client = _fixture.Api.WithMasterSecret(MasterSecret).CreateClient();

        var scope = projectId ?? _fixture.Api.ProjectId;
        if (scope != Guid.Empty)
        {
            client.DefaultRequestHeaders.Add("X-Project-Id", scope.ToString());
        }

        if (secret is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        }

        return client;
    }

    // (1) The body of the boundary. Delete the deny branch in CredentialAuthenticationMiddleware and
    // this goes green on a 200.
    [Fact]
    public async Task A_request_with_no_secret_is_refused_when_a_master_secret_is_injected()
    {
        var response = await EnforcedClient().GetAsync("/api/schema/tables", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var error = await response.Content.ReadFromJsonAsync<ErrorResponse>(TestContext.Current.CancellationToken);
        error!.Code.Should().Be("UNAUTHENTICATED");
    }

    // (2) The bypass that a check placed inside SecurityContextMiddleware would have left open:
    // that middleware only runs its body when X-Project-Id is present and parses, so enforcement
    // living there could be skipped by omitting the header entirely.
    [Fact]
    public async Task Omitting_the_project_header_does_not_skip_authentication()
    {
        var client = _fixture.Api.WithMasterSecret(MasterSecret).CreateClient();

        var response = await client.GetAsync("/api/schema/tables", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "an unauthenticated request must be refused on its own account, not only when it also " +
            "names a project — otherwise the header is the switch that turns the boundary off");
    }

    // (3) Presence is not the same as being correct: a check that only asked whether a header
    // existed would pass (1) and (2) and still authenticate anybody.
    [Fact]
    public async Task An_unrecognized_secret_is_refused()
    {
        var response = await EnforcedClient("mdb_not_a_real_secret").GetAsync("/api/schema/tables", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_master_secret_is_accepted()
    {
        var response = await EnforcedClient(MasterSecret).GetAsync("/api/schema/tables", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // (4) Enforcement is opt-in on the master secret being injected. Without this, a deployment
    // that supplies nothing would break on upgrade — and the claim the docs make about the
    // unconfigured shape would stop being true.
    [Fact]
    public async Task Without_an_injected_master_secret_nothing_is_required()
    {
        var response = await _fixture.Api.Client.GetAsync("/api/schema/tables", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // (5) The exemption list is the service's entire unauthenticated surface, so it is pinned
    // rather than left to whoever edits the middleware next.
    [Theory]
    [InlineData("/health")]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    [InlineData("/metrics")]
    public async Task Machine_surfaces_answer_without_a_secret(string route)
    {
        var response = await EnforcedClient().GetAsync(route, TestContext.Current.CancellationToken);

        response.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized,
            "an orchestrator polls health and a scraper collects metrics before any credential is " +
            "distributed; neither reads project data");
    }

    // The list above pins what the middleware exempts; it cannot see a route served ahead of the
    // middleware. The OpenAPI document and its UI are such routes: registered before authentication
    // they answered without a secret while the exemption list still read "health and metrics only".
    // The master secret reaching the document first, so the refusal below is the boundary and not a
    // route that was never there.
    [Theory]
    [InlineData("/swagger/v1/swagger.json")]
    [InlineData("/swagger/index.html")]
    public async Task The_machine_readable_contract_needs_a_secret_like_everything_else(string route)
    {
        var served = await EnforcedClient(MasterSecret).GetAsync(route, TestContext.Current.CancellationToken);
        served.StatusCode.Should().Be(HttpStatusCode.OK, "the route exists for a caller holding the secret");

        var refused = await EnforcedClient().GetAsync(route, TestContext.Current.CancellationToken);
        refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "the exemption list is the entire unauthenticated surface; a route served ahead of the middleware is an unlisted member of it");
    }

    // Moving the contract behind authentication must not take it away from a deployment that enforces
    // nothing: there it is served as it always was.
    [Fact]
    public async Task Without_an_injected_master_secret_the_contract_is_served_to_anyone()
    {
        var response = await _fixture.Api.Client.GetAsync("/swagger/v1/swagger.json", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public void The_exemption_list_does_not_grow_unnoticed()
    {
        CredentialAuthenticationMiddleware.ExemptPathPrefixes.Should().BeEquivalentTo(
            ExpectedExemptPrefixes,
            "every prefix here is a route that answers without a secret — adding one is a change to " +
            "the attack surface and belongs in a commit that says so");
    }

    // (6) The acyclic-bootstrap invariant. The previous machinery died of a bootstrap circle;
    // "there is no circle now" has to be a test, not a claim in a design document.
    [Fact]
    public async Task No_route_can_mint_a_reserved_role()
    {
        var master = EnforcedClient(MasterSecret);

        foreach (var reserved in ReservedRoleAttempts)
        {
            var response = await master.PostAsJsonAsync("/api/security/secrets", new IssueSecretApiRequest
            {
                Name = $"escalation-attempt-{reserved}",
                Role = reserved
            }, TestContext.Current.CancellationToken);

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
                $"'{reserved}' is reserved: privilege must originate at start-up, never in-band");
        }
    }

    [Fact]
    public async Task An_issued_secret_cannot_manage_secrets()
    {
        var master = EnforcedClient(MasterSecret);
        var issued = await IssueAsync(master, "delegate", "writer");

        var response = await EnforcedClient(issued).GetAsync("/api/security/secrets", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "issuing credentials is the master secret's authority alone");
    }

    [Fact]
    public async Task An_issued_secret_authenticates_and_a_revoked_one_stops()
    {
        var master = EnforcedClient(MasterSecret);
        var issued = await IssueAsync(master, "revocation-subject", "reader");

        var before = await EnforcedClient(issued).GetAsync("/api/schema/tables", TestContext.Current.CancellationToken);
        before.StatusCode.Should().Be(HttpStatusCode.OK);

        var listed = await master.GetFromJsonAsync<List<SecretResponse>>("/api/security/secrets", TestContext.Current.CancellationToken);
        var subject = listed!.First(s => s.Name == "revocation-subject");

        var revoked = await master.DeleteAsync($"/api/security/secrets/{subject.SecretId}", TestContext.Current.CancellationToken);
        revoked.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var after = await EnforcedClient(issued).GetAsync("/api/schema/tables", TestContext.Current.CancellationToken);
        after.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "revocation that leaves the credential working is bookkeeping, not revocation");
    }

    [Fact]
    public async Task A_secret_confined_to_a_project_cannot_address_another()
    {
        var master = EnforcedClient(MasterSecret);
        var confined = await IssueAsync(master, "confined", "reader", _fixture.Api.ProjectId);

        var ownProject = await EnforcedClient(confined).GetAsync("/api/schema/tables", TestContext.Current.CancellationToken);
        ownProject.StatusCode.Should().Be(HttpStatusCode.OK);

        var otherProject = await EnforcedClient(confined, Guid.NewGuid()).GetAsync("/api/schema/tables", TestContext.Current.CancellationToken);
        otherProject.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "a project column that no check reads is a boundary that exists only in the schema");
    }

    [Fact]
    public async Task A_secret_confined_to_a_deleted_project_is_told_the_project_is_gone()
    {
        var ct = TestContext.Current.CancellationToken;
        var master = EnforcedClient(MasterSecret);
        var project = await CreateProjectAsync(master);
        var confined = await IssueAsync(master, "confined-deleted", "reader", project.Id);
        (await master.DeleteAsync($"/api/projects/{project.Id}", ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var response = await EnforcedClient(confined, project.Id).GetAsync("/api/schema/tables", ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "the secret is still valid for its project; the project is what no longer exists");
        (await response.Content.ReadFromJsonAsync<ErrorResponse>(ct))!.Code.Should().Be("PROJECT_NOT_FOUND");
    }

    // (7) A placeholder existing is not the same as it being filled. The role has to survive the
    // whole way from the issued secret to the policy PostgreSQL evaluates -- which is a different
    // proposition from 'SecurityContext has a Role property', and the one that matters.
    [Fact]
    public async Task The_role_an_issued_secret_carries_reaches_row_level_security()
    {
        var master = EnforcedClient(MasterSecret);
        var analystSecret = await IssueAsync(master, "analyst-key", "analyst");

        // Run the real middleware over a real request and keep the context it produces. Rebuilding
        // that context by hand here would make this test agree with itself rather than with the
        // code that runs in production.
        var services = _fixture.Api.Services;
        var accessor = new SecurityContextAccessor();

        // Captured inside the continuation rather than read after the await: the accessor stores the
        // context in an AsyncLocal, and an AsyncLocal assigned inside a method does not flow back
        // out to its caller. Downstream is the only place the context is ever observed in
        // production, so this is also the honest place to observe it here.
        SecurityContext? observed = null;
        var middleware = new CredentialAuthenticationMiddleware(_ =>
        {
            observed = accessor.ContextOrNull;
            return Task.CompletedTask;
        });

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Authorization = $"Bearer {analystSecret}";
        accessor.SetContext(SecurityContext.Anonymous(_fixture.Api.ProjectId));

        await middleware.InvokeAsync(
            httpContext,
            new SecretOptions { MasterSecret = MasterSecret },
            new TokenOptions(),
            services.GetRequiredService<ISecretService>(),
            accessor);

        observed.Should().NotBeNull("the request must have been let through, not denied");
        var authenticated = observed!;
        authenticated.IsAuthenticated.Should().BeTrue();
        authenticated.Role.Should().Be("analyst");
        authenticated.BypassRls.Should().BeFalse("only the master secret bypasses row-level security");

        // Now the second half: a read made as that context, through the service's own data service
        // and connection factory, must be let through by a policy that asks for the role.
        var tableName = $"rls_role_probe_{Guid.NewGuid():N}"[..24];
        var schemaManager = services.GetRequiredService<MorphDB.Core.Abstractions.ISchemaManager>();
        var table = await schemaManager.CreateTableAsync(new CreateTableRequest
        {
            ProjectId = _fixture.Api.ProjectId,
            LogicalName = tableName,
            Columns =
            [
                new CreateColumnRequest
                {
                    LogicalName = "title",
                    DataType = MorphDataType.Text,
                    IsNullable = true
                }
            ]
        }, TestContext.Current.CancellationToken);

        var policies = services.GetRequiredService<ISecurityPolicyService>();
        await policies.CreatePolicyAsync(_fixture.Api.ProjectId, new CreatePolicyRequest
        {
            Name = "analysts-only",
            TableName = tableName,
            PolicyType = PolicyType.Select,
            Expression = "{{role}} = 'analyst'"
        }, TestContext.Current.CancellationToken);

        var data = services.GetRequiredService<MorphDB.Core.Abstractions.IMorphDataService>();
        await RowLevelSecurityHarness.As(SecurityContext.Service(_fixture.Api.ProjectId), () => data.InsertAsync(
            _fixture.Api.ProjectId, table.LogicalName, new Dictionary<string, object?> { ["title"] = "for analysts" }));

        Task<long> RowsReadAsAsync(SecurityContext caller) => RowLevelSecurityHarness.As(
            caller, () => data.Query(_fixture.Api.ProjectId).From(table.LogicalName).CountAsync());

        (await RowsReadAsAsync(authenticated)).Should().Be(1,
            "the role the secret carries is what {{role}} resolves to — a placeholder that resolves " +
            "to NULL would silently match nothing and look like a working policy");

        var anotherRole = new SecurityContext { ProjectId = _fixture.Api.ProjectId, IsAuthenticated = true, Role = "reader" };
        (await RowsReadAsAsync(anotherRole)).Should().Be(0, "the policy asks for the role, and this is not it");
    }

    // (8) The project routes take their project from the path, not the header. The header check alone
    // let a secret confined to one project name its own project in the header and then read, rename,
    // create and delete others through /api/projects/{id}. Confinement has to hold wherever the
    // project comes from, and managing projects is administration, not data access.
    [Fact]
    public async Task A_confined_secret_cannot_reach_another_project_through_its_path()
    {
        var master = EnforcedClient(MasterSecret);
        var other = await CreateProjectAsync(master);
        var confined = EnforcedClient(await IssueAsync(master, "confined-routes", "reader", _fixture.Api.ProjectId));
        var ct = TestContext.Current.CancellationToken;

        (await confined.GetAsync($"/api/projects/{other.Id}", ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await confined.GetAsync($"/api/projects/{other.Id}/stats", ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await confined.GetAsync($"/api/projects/{other.Id}/health", ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await confined.GetAsync($"/api/projects/{other.Id}/audit/logs", ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await confined.GetAsync($"/api/projects/slug/{other.Slug}", ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await confined.GetAsync($"/api/projects/slug/no-such-slug-{Guid.NewGuid():N}", ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "an unknown slug and someone else's must not be told apart");

        (await confined.GetAsync($"/api/projects/{_fixture.Api.ProjectId}", ct)).StatusCode.Should().Be(HttpStatusCode.OK,
            "its own project stays readable");

        (await master.GetAsync($"/api/projects/{other.Id}", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_confined_secret_lists_only_its_own_project()
    {
        var master = EnforcedClient(MasterSecret);
        await CreateProjectAsync(master);
        var confined = EnforcedClient(await IssueAsync(master, "confined-list", "reader", _fixture.Api.ProjectId));

        var page = await confined.GetFromJsonAsync<PagedResponse<ProjectApiResponse>>("/api/projects?count=true", TestContext.Current.CancellationToken);

        page!.Data.Select(p => p.Id).Should().Equal(_fixture.Api.ProjectId);
        page.Pagination.TotalCount.Should().Be(1);
    }

    [Fact]
    public async Task A_confined_secret_that_names_no_project_addresses_its_own()
    {
        var master = EnforcedClient(MasterSecret);
        var other = await CreateProjectAsync(master);
        var secret = await IssueAsync(master, "confined-no-header", "reader", _fixture.Api.ProjectId);
        var confined = EnforcedClient(secret, Guid.Empty);
        var ct = TestContext.Current.CancellationToken;

        // No X-Project-Id: the one project the secret can reach is the one it asks for.
        (await confined.GetAsync($"/api/projects/{_fixture.Api.ProjectId}", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await confined.GetAsync("/api/schema/tables", ct)).StatusCode.Should().Be(HttpStatusCode.OK, "a project-scoped route reads its project");
        var page = await confined.GetFromJsonAsync<PagedResponse<ProjectApiResponse>>("/api/projects?count=true", ct);
        page!.Data.Select(p => p.Id).Should().Equal(_fixture.Api.ProjectId);

        // Naming another project is still refused, by header and by path.
        (await EnforcedClient(secret, other.Id).GetAsync("/api/schema/tables", ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await confined.GetAsync($"/api/projects/{other.Id}", ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // A secret for every project that names none still has no project to read.
        var unconfined = EnforcedClient(await IssueAsync(master, "unconfined-no-header", "reader", null), Guid.Empty);
        (await unconfined.GetAsync("/api/schema/tables", ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(null)]   // an issued secret for every project
    [InlineData("own")]  // confined to the fixture project — even its own project is not its to manage
    public async Task Only_the_master_secret_creates_changes_or_deletes_projects(string? confinement)
    {
        var master = EnforcedClient(MasterSecret);
        var target = await CreateProjectAsync(master);
        var issued = EnforcedClient(await IssueAsync(master, $"manage-{confinement ?? "all"}", "writer",
            confinement is null ? null : _fixture.Api.ProjectId));
        var ct = TestContext.Current.CancellationToken;

        (await issued.PostAsJsonAsync("/api/projects", new { Name = UniqueProjectName() }, ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await issued.PatchAsJsonAsync($"/api/projects/{target.Id}", new { Name = "renamed" }, ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await issued.DeleteAsync($"/api/projects/{target.Id}", ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await issued.DeleteAsync($"/api/projects/{_fixture.Api.ProjectId}", ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await master.GetAsync($"/api/projects/{target.Id}", ct)).StatusCode.Should().Be(HttpStatusCode.OK, "nothing was deleted");
        (await master.PatchAsJsonAsync($"/api/projects/{target.Id}", new { Name = "renamed_by_master" }, ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await master.DeleteAsync($"/api/projects/{target.Id}", ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    // (9) The checks above name the routes that exist today. A route added later that takes its
    // project from the path would be as open as these were unless it remembers to ask — so this
    // walks every endpoint the service maps and addresses each one that carries a project in its
    // path at another project, with every method it answers.
    [Fact]
    public async Task Every_route_that_takes_its_project_from_the_path_refuses_a_secret_confined_elsewhere()
    {
        var master = EnforcedClient(MasterSecret);
        var other = await CreateProjectAsync(master);
        var confined = EnforcedClient(await IssueAsync(master, "confined-every-route", "reader", _fixture.Api.ProjectId));
        var ct = TestContext.Current.CancellationToken;

        var endpoints = _fixture.Api.WithMasterSecret(MasterSecret).Services
            .GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => TakesProjectFromPath(e.RoutePattern))
            .ToList();
        endpoints.Should().NotBeEmpty("the project and audit routes take their project from the path");

        var open = new List<string>();
        foreach (var endpoint in endpoints)
        {
            var path = "/" + string.Concat(endpoint.RoutePattern.PathSegments.Select(segment =>
                "/" + string.Concat(segment.Parts.Select(part => part switch
                {
                    RoutePatternLiteralPart literal => literal.Content,
                    RoutePatternParameterPart { Name: "id" or "projectId" } => other.Id.ToString(),
                    RoutePatternParameterPart { Name: "slug" } => other.Slug,
                    RoutePatternParameterPart => Guid.NewGuid().ToString(),
                    _ => string.Empty,
                })))).TrimStart('/');
            foreach (var method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["GET"])
            {
                using var request = new HttpRequestMessage(new HttpMethod(method), path);
                if (method is "POST" or "PUT" or "PATCH")
                {
                    request.Content = JsonContent.Create(new { name = "confined_probe" });
                }

                var response = await confined.SendAsync(request, ct);
                if (response.StatusCode != HttpStatusCode.Forbidden)
                {
                    open.Add($"{method} {path} -> {(int)response.StatusCode}");
                }
            }
        }

        open.Should().BeEmpty("a secret confined to one project must not reach another through any route's path");
        (await master.GetAsync($"/api/projects/{other.Id}", ct)).StatusCode.Should().Be(HttpStatusCode.OK, "nothing the probe sent changed the project");
    }

    // (10) The exemption list pins what the middleware lets through and the checks above name routes by hand;
    // neither sees a route the service maps that answers a caller with no credential at all. This walks every
    // endpoint the host maps and addresses each with every method it answers, holding the one sentence the
    // docs make -- every route but the probes needs a secret -- to the routes as the host registers them,
    // rather than to the ones someone remembered to list.
    [Fact]
    public async Task Every_mapped_route_but_the_probes_refuses_a_request_that_presents_no_credential()
    {
        var client = EnforcedClient();
        var ct = TestContext.Current.CancellationToken;

        var endpoints = _fixture.Api.WithMasterSecret(MasterSecret).Services
            .GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .ToList();
        endpoints.Should().NotBeEmpty("the service maps its routes through the endpoint data source");

        var answered = new List<string>();
        var probed = 0;
        foreach (var endpoint in endpoints)
        {
            var path = "/" + string.Concat(endpoint.RoutePattern.PathSegments.Select(segment =>
                "/" + string.Concat(segment.Parts.Select(part => part switch
                {
                    RoutePatternLiteralPart literal => literal.Content,
                    RoutePatternParameterPart => Guid.NewGuid().ToString(),
                    _ => string.Empty,
                })))).TrimStart('/');
            if (ExpectedExemptPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            foreach (var method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["GET"])
            {
                using var request = new HttpRequestMessage(new HttpMethod(method), path);
                if (method is "POST" or "PUT" or "PATCH")
                {
                    request.Content = JsonContent.Create(new { name = "no_credential_probe" });
                }

                var response = await client.SendAsync(request, ct);
                probed++;
                if (response.StatusCode != HttpStatusCode.Unauthorized)
                {
                    answered.Add($"{method} {endpoint.RoutePattern.RawText} -> {(int)response.StatusCode}");
                }
            }
        }

        probed.Should().BeGreaterThan(100, "the service maps well over a hundred route and method pairs; a walk that found few is not walking the host");
        answered.Should().BeEmpty("a route that answers a caller with no credential is an unlisted member of the unauthenticated surface");
    }

    private static bool TakesProjectFromPath(RoutePattern pattern) =>
        pattern.Parameters.Any(p => p.Name == "projectId")
        || (pattern.RawText?.StartsWith("api/projects/", StringComparison.OrdinalIgnoreCase) == true
            && pattern.Parameters.Any(p => p.Name is "id" or "slug"));

    private static async Task<ProjectApiResponse> CreateProjectAsync(HttpClient master)
    {
        var response = await master.PostAsJsonAsync("/api/projects", new { Name = UniqueProjectName() });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ProjectApiResponse>())!;
    }

    private static string UniqueProjectName() => $"secproj_{Guid.NewGuid():N}"[..28];

    private static async Task<string> IssueAsync(
        HttpClient master,
        string name,
        string role,
        Guid? projectId = null)
    {
        var response = await master.PostAsJsonAsync("/api/security/secrets", new IssueSecretApiRequest
        {
            Name = name,
            Role = role,
            ProjectId = projectId
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var issued = await response.Content.ReadFromJsonAsync<IssuedSecretResponse>();
        issued!.Secret.Should().StartWith("mdb_");
        return issued.Secret;
    }

    // (5b) The exemption list is only meaningful if the *non*-exempt surfaces are actually covered.
    // This service is not only controllers: GraphQL and the SignalR hub are mapped separately, and
    // a middleware that happened to sit in the wrong place could leave either wide open while every
    // REST test above still passed. The docs now tell consumers that every endpoint but the probes
    // requires a secret -- these hold that sentence to the two surfaces it is easiest to forget.
    [Theory]
    [InlineData("/graphql")]
    [InlineData("/hubs/morph/negotiate")]
    public async Task Non_rest_surfaces_are_covered_too(string route)
    {
        var response = await EnforcedClient().PostAsync(route, new StringContent("{}", Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            $"{route} is not on the exemption list, so it must answer like every other endpoint -- " +
            "a boundary that holds on REST and not on GraphQL is not a boundary");
    }

    // The plaintext is promised to exist "exactly once, in the response that issues it", and only a
    // hash is stored. Audit logging runs one middleware after authentication and records every
    // request, so that promise is only true for as long as the audit record stays clear of the
    // Authorization header and the issuance response body.
    [Fact]
    public async Task The_audit_trail_records_who_acted_without_recording_the_credential()
    {
        var master = EnforcedClient(MasterSecret);
        var issued = await IssueAsync(master, "audit-subject", "reader");

        await EnforcedClient(issued).GetAsync("/api/schema/tables", TestContext.Current.CancellationToken);

        var listed = await master.GetFromJsonAsync<List<SecretResponse>>("/api/security/secrets", TestContext.Current.CancellationToken);
        var subject = listed!.First(s => s.Name == "audit-subject").SecretId.ToString();

        // The audit log is written after the request is answered, so the entry is waited for.
        var auditService = _fixture.Api.Services.GetRequiredService<IAuditService>();
        var serialized = "";
        for (var deadline = DateTime.UtcNow.AddSeconds(15); DateTime.UtcNow < deadline && !serialized.Contains(subject, StringComparison.Ordinal);)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
            serialized = JsonSerializer.Serialize(
                await auditService.QueryAsync(_fixture.Api.ProjectId, new AuditLogQuery(), TestContext.Current.CancellationToken));
        }

        serialized.Should().NotContain(issued,
            "an issued secret written into the audit trail is a credential stored in cleartext, " +
            "which is the whole thing hashing it at rest was for");
        serialized.Should().NotContain(MasterSecret,
            "the master secret rides on every authenticated request as a header");

        // The other half: an audit trail that cannot say who acted is worth less than one that can,
        // and now that the caller is identified there is no reason to keep recording nobody.
        serialized.Should().Contain(subject,
            "the secret's id names the actor without being the credential");
    }

    // Diagnostics describe the whole service — every project's queries and the database the service
    // connects to — so a secret confined to one project, or any issued secret, reads none of them.
    [Fact]
    public async Task Only_the_master_secret_reads_or_resets_service_diagnostics()
    {
        var ct = TestContext.Current.CancellationToken;
        var master = EnforcedClient(MasterSecret);
        var confined = EnforcedClient(await IssueAsync(master, "diag-confined", "reader", _fixture.Api.ProjectId));
        var unconfined = EnforcedClient(await IssueAsync(master, "diag-unconfined", "writer"));

        foreach (var client in new[] { confined, unconfined })
        {
            foreach (var get in new[] { "/api/diagnostics/queries/stats", "/api/diagnostics/queries/slow", "/api/diagnostics/pool", "/api/diagnostics/shutdown" })
            {
                (await client.GetAsync(get, ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden, get);
            }

            (await client.PostAsync("/api/diagnostics/queries/stats/reset", null, ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        (await master.GetAsync("/api/diagnostics/pool", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await master.GetAsync("/api/diagnostics/queries/slow", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
