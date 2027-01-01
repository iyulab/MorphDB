using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MorphDB.Service.Controllers;
using MorphDB.Service.Models.Api;
using MorphDB.Tests.Fixtures;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// A row of a table that keeps its deleted rows is deleted by marking it, and a relation's <c>onDelete</c> means the same
/// there as where the row is removed: rows that point at it refuse the delete, go with it, or stop pointing at it. The
/// database acts on <c>onDelete</c> only when a row is removed, so such a parent used to be deleted under its children.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public sealed class SoftDeleteReferenceContractTests
{
    private readonly HttpClient _client;

    public SoftDeleteReferenceContractTests(ApiIntegrationFixture fixture) => _client = fixture.Api.Client;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<string> CreateTableAsync(string name, bool softDelete, bool required = false)
    {
        var table = $"{name}_{Guid.NewGuid():N}"[..20];
        await CreatedAsync(_client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns =
            [
                new CreateColumnApiRequest { Name = "label", Type = "text" },
                new CreateColumnApiRequest { Name = "parent_id", Type = "uuid", Nullable = !required },
            ],
            SystemColumns = new SystemColumnOptionsApiRequest { SoftDelete = softDelete },
        }, Ct));
        return table;
    }

    private async Task RelateAsync(string child, string parent, string onDelete, bool enforce = true) =>
        await CreatedAsync(_client.PostAsJsonAsync("/api/schema/relations", new CreateRelationApiRequest
        {
            Name = $"sr_{Guid.NewGuid():N}"[..20],
            SourceTable = child,
            SourceColumn = "parent_id",
            TargetTable = parent,
            TargetColumn = "_id",
            OnDelete = onDelete,
            EnforceOnWrite = enforce,
        }, Ct));

    private async Task<(string Parents, string Children, Guid Parent, Guid Child)> FamilyAsync(string onDelete, bool childrenKept, bool enforce = true)
    {
        var parents = await CreateTableAsync("sr_parent", softDelete: true);
        var children = await CreateTableAsync("sr_child", childrenKept);
        await RelateAsync(children, parents, onDelete, enforce);
        var parent = await InsertAsync(parents, "p");
        return (parents, children, parent, await InsertAsync(children, "c", parent));
    }

    [Theory]
    [InlineData("no-action", true)]
    [InlineData("no-action", false)]
    [InlineData("restrict", true)]
    [InlineData("restrict", false)]
    public async Task A_row_still_pointed_at_is_not_deleted_by_id_or_by_filter(string onDelete, bool childrenKept)
    {
        var f = await FamilyAsync(onDelete, childrenKept);
        await InsertAsync(f.Parents, "p");

        foreach (var door in new[] { $"/api/data/{f.Parents}/{f.Parent}", $"/api/batch/data/{f.Parents}?filter=label:eq:p" })
        {
            var refused = await _client.DeleteAsync(door, Ct);
            refused.StatusCode.Should().Be(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync(Ct));
            (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain("ROW_REFERENCED").And.NotContain("sr_child");
        }

        (await CountAsync(f.Parents)).Should().Be(2, "nothing was deleted");

        (await _client.DeleteAsync($"/api/data/{f.Children}/{f.Child}", Ct)).IsSuccessStatusCode.Should().BeTrue();
        (await _client.DeleteAsync($"/api/data/{f.Parents}/{f.Parent}", Ct)).IsSuccessStatusCode.Should().BeTrue("a deleted child holds nothing");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cascade_deletes_the_children_as_their_own_table_deletes(bool childrenKept)
    {
        var f = await FamilyAsync("cascade", childrenKept);
        var other = await InsertAsync(f.Children, "other", await InsertAsync(f.Parents, "q"));

        (await _client.DeleteAsync($"/api/data/{f.Parents}/{f.Parent}", Ct)).IsSuccessStatusCode.Should().BeTrue();

        (await _client.GetAsync($"/api/data/{f.Children}/{f.Child}", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _client.GetAsync($"/api/data/{f.Children}/{other}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK, "it has another parent");
        (await CountAsync(f.Children, includeDeleted: true)).Should().Be(childrenKept ? 2 : 1);
    }

    [Fact]
    public async Task Cascade_goes_on_from_the_children_and_a_refusal_further_down_undoes_all_of_it()
    {
        var f = await FamilyAsync("cascade", childrenKept: true);
        var grandchildren = await CreateTableAsync("sr_grand", softDelete: true);
        await RelateAsync(grandchildren, f.Children, "restrict");
        var grandchild = await InsertAsync(grandchildren, "g", f.Child);

        (await _client.DeleteAsync($"/api/data/{f.Parents}/{f.Parent}", Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _client.GetAsync($"/api/data/{f.Children}/{f.Child}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await _client.DeleteAsync($"/api/data/{grandchildren}/{grandchild}", Ct)).IsSuccessStatusCode.Should().BeTrue();
        (await _client.DeleteAsync($"/api/data/{f.Parents}/{f.Parent}", Ct)).IsSuccessStatusCode.Should().BeTrue();
        (await _client.GetAsync($"/api/data/{f.Children}/{f.Child}", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("set-null")]
    [InlineData("set-default")]
    public async Task Set_null_and_set_default_leave_the_children_pointing_at_nothing(string onDelete)
    {
        var f = await FamilyAsync(onDelete, childrenKept: true);

        (await _client.DeleteAsync($"/api/data/{f.Parents}/{f.Parent}", Ct)).IsSuccessStatusCode.Should().BeTrue();

        var child = await _client.GetFromJsonAsync<DataRecordResponse>($"/api/data/{f.Children}/{f.Child}", Ct);
        (child!.Data["parent_id"] is null or JsonElement { ValueKind: JsonValueKind.Null }).Should().BeTrue();
    }

    [Fact]
    public async Task A_tree_deleted_whole_is_deleted_and_a_part_of_it_that_is_pointed_at_is_not()
    {
        var tree = await CreateTableAsync("sr_tree", softDelete: true);
        await RelateAsync(tree, tree, "no-action");
        var root = await InsertAsync(tree, "node");
        await InsertAsync(tree, "node", root);

        (await _client.DeleteAsync($"/api/data/{tree}/{root}", Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var whole = await _client.DeleteAsync($"/api/batch/data/{tree}?filter=label:eq:node", Ct);
        whole.IsSuccessStatusCode.Should().BeTrue(await whole.Content.ReadAsStringAsync(Ct));
        (await CountAsync(tree)).Should().Be(0);
    }

    [Fact]
    public async Task A_relation_that_does_not_enforce_holds_nothing()
    {
        var f = await FamilyAsync("restrict", childrenKept: true, enforce: false);

        (await _client.DeleteAsync($"/api/data/{f.Parents}/{f.Parent}", Ct)).IsSuccessStatusCode.Should().BeTrue();
        (await _client.GetAsync($"/api/data/{f.Children}/{f.Child}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<int> CountAsync(string table, bool includeDeleted = false) =>
        (await _client.GetFromJsonAsync<PagedResponse<DataRecordResponse>>($"/api/data/{table}?includeDeleted={(includeDeleted ? "true" : "false")}", Ct))!.Data.Count;

    private static async Task CreatedAsync(Task<HttpResponseMessage> request)
    {
        var response = await request;
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
    }

    private async Task<Guid> InsertAsync(string table, string label, Guid? parent = null)
    {
        var response = await _client.PostAsJsonAsync($"/api/data/{table}", new Dictionary<string, object?> { ["label"] = label, ["parent_id"] = parent }, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<DataRecordResponse>(Ct))!.Id;
    }
}
