using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MorphDB.Core.Abstractions;
using MorphDB.Core.Models;
using MorphDB.Service.Models.Api;
using MorphDB.Tests.Fixtures;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// A CHECK reads the columns it names by their logical names, and the evaluator skips a comparison whose field has no
/// value. A rename that left a CHECK reading the old name would leave a declared constraint constraining nothing — the
/// state the declaration gate refuses to store. So a rename rewrites every CHECK of the table that reads the column, in
/// the same step: its own and each other column's. Only the name as a field changes; a quoted literal that happens to
/// read the same is left alone. A name the CHECK grammar cannot write as a field is refused while a CHECK reads the column.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class CheckColumnRenameContractTests
{
    private readonly ApiIntegrationFixture _fixture;
    private readonly HttpClient _client;

    public CheckColumnRenameContractTests(ApiIntegrationFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Api.Client;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Renaming_a_column_keeps_its_own_check_constraining_under_the_new_name()
    {
        var table = await CreateAsync("chk_ren_own", new CreateColumnApiRequest { Name = "qty", Type = "integer", Check = "qty > 0" });

        var renamed = await PatchAsync(table, "qty", name: "amount");
        renamed.StatusCode.Should().Be(HttpStatusCode.OK, await renamed.Content.ReadAsStringAsync(Ct));

        (await InsertAsync(table, new() { ["amount"] = -1 })).StatusCode.Should().Be(HttpStatusCode.BadRequest, "the check still constrains");
        (await InsertAsync(table, new() { ["amount"] = 3 })).StatusCode.Should().Be(HttpStatusCode.Created);
        (await CheckOfAsync(table, "amount")).Should().Be("amount > 0");
    }

    [Fact]
    public async Task Renaming_a_column_keeps_the_checks_of_other_columns_that_read_it_constraining()
    {
        var table = await CreateAsync(
            "chk_ren_sib",
            new CreateColumnApiRequest { Name = "low", Type = "integer", Nullable = true },
            new CreateColumnApiRequest { Name = "high", Type = "integer", Nullable = true, Check = "high >= low" });

        (await PatchAsync(table, "low", name: "floor")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await InsertAsync(table, new() { ["floor"] = 9, ["high"] = 5 })).StatusCode.Should().Be(HttpStatusCode.BadRequest, "the sibling's check still constrains");
        (await InsertAsync(table, new() { ["floor"] = 1, ["high"] = 5 })).StatusCode.Should().Be(HttpStatusCode.Created);
        (await CheckOfAsync(table, "high")).Should().Be("high >= floor");
    }

    [Fact]
    public async Task Renaming_a_column_leaves_a_quoted_literal_that_reads_like_its_name_as_it_is()
    {
        var table = await CreateAsync(
            "chk_ren_lit",
            new CreateColumnApiRequest { Name = "status", Type = "text", Check = "status != 'status' AND (status MATCHES '^[a-z]+$')" });

        (await PatchAsync(table, "status", name: "state")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await InsertAsync(table, new() { ["state"] = "status" })).StatusCode.Should().Be(HttpStatusCode.BadRequest, "the literal is a value, not the column");
        (await InsertAsync(table, new() { ["state"] = "Open" })).StatusCode.Should().Be(HttpStatusCode.BadRequest, "the pattern still constrains");
        (await InsertAsync(table, new() { ["state"] = "state" })).StatusCode.Should().Be(HttpStatusCode.Created);
        (await CheckOfAsync(table, "state")).Should().Be("state != 'status' AND (state MATCHES '^[a-z]+$')");
    }

    [Fact]
    public async Task A_rename_that_also_changes_the_type_keeps_the_checks_that_read_the_column_constraining()
    {
        var table = await CreateAsync(
            "chk_ren_type",
            new CreateColumnApiRequest { Name = "low", Type = "integer", Nullable = true },
            new CreateColumnApiRequest { Name = "high", Type = "integer", Nullable = true, Check = "high >= low" });

        (await PatchAsync(table, "low", name: "floor", type: "decimal")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await InsertAsync(table, new() { ["floor"] = 9.5, ["high"] = 5 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await CheckOfAsync(table, "high")).Should().Be("high >= floor");
    }

    [Fact]
    public async Task A_rename_that_also_replaces_the_own_check_keeps_the_one_given()
    {
        var table = await CreateAsync("chk_ren_repl", new CreateColumnApiRequest { Name = "qty", Type = "integer", Check = "qty > 0" });

        (await PatchAsync(table, "qty", name: "amount", check: "amount > 10")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await InsertAsync(table, new() { ["amount"] = 5 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await CheckOfAsync(table, "amount")).Should().Be("amount > 10");
    }

    [Fact]
    public async Task A_name_a_check_cannot_read_as_a_field_is_refused_while_a_check_reads_the_column()
    {
        var table = await CreateAsync(
            "chk_ren_bad",
            new CreateColumnApiRequest { Name = "low", Type = "integer", Nullable = true },
            new CreateColumnApiRequest { Name = "high", Type = "integer", Nullable = true, Check = "high >= low" },
            new CreateColumnApiRequest { Name = "note", Type = "text", Nullable = true });

        // A space is no part of a field, and `null` would be read as the literal.
        foreach (var name in (string[])["low mark", "null"])
        {
            var refused = await PatchAsync(table, "low", name: name);
            var text = await refused.Content.ReadAsStringAsync(Ct);
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
            var error = JsonElement.Parse(text);
            error.GetProperty("code").GetString().Should().Be("COLUMN_USED_BY_CHECK");
            error.GetProperty("message").GetString().Should().Contain("high >= low");
            PhysicalNameGuard.FindPhysicalNames(text).Should().BeEmpty("the refusal must not carry a physical name");
        }

        (await CheckOfAsync(table, "high")).Should().Be("high >= low", "a refused rename changes nothing");
        (await InsertAsync(table, new() { ["low"] = 9, ["high"] = 5 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await PatchAsync(table, "note", name: "low mark")).StatusCode
            .Should().Be(HttpStatusCode.OK, "a column no check reads takes any name");
        (await PatchAsync(table, "high", name: "high mark", check: " ")).StatusCode
            .Should().Be(HttpStatusCode.OK, "a check cleared in the same change no longer reads the column");
    }

    [Fact]
    public async Task Renaming_through_the_schema_manager_rewrites_the_checks_as_well()
    {
        var table = await CreateAsync(
            "chk_ren_mgr",
            new CreateColumnApiRequest { Name = "low", Type = "integer", Nullable = true },
            new CreateColumnApiRequest { Name = "high", Type = "integer", Nullable = true, Check = "high >= low AND high < 100" });

        using (var scope = _fixture.Api.Services.CreateScope())
        {
            var schema = scope.ServiceProvider.GetRequiredService<ISchemaManager>();
            var metadata = (await schema.GetTableAsync(_fixture.Api.ProjectId, table, Ct))!;
            await schema.RenameColumnAsync(new RenameColumnRequest
            {
                ColumnId = metadata.Columns.Single(c => c.LogicalName == "low").ColumnId,
                NewLogicalName = "floor",
                ExpectedVersion = metadata.SchemaVersion,
            }, Ct);
        }

        (await InsertAsync(table, new() { ["floor"] = 9, ["high"] = 5 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await CheckOfAsync(table, "high")).Should().Be("high >= floor AND high < 100");
    }

    private static string Name(string prefix) => $"{prefix}_{Guid.NewGuid():N}"[..24];

    private async Task<string> CreateAsync(string prefix, params CreateColumnApiRequest[] columns)
    {
        var table = Name(prefix);
        var response = await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest { Name = table, Columns = [.. columns] }, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return table;
    }

    private async Task<HttpResponseMessage> PatchAsync(string table, string column, string? name = null, string? type = null, string? check = null)
    {
        var current = await _client.GetFromJsonAsync<JsonElement>($"/api/schema/tables/{table}", Ct);
        return await _client.PatchAsJsonAsync(
            $"/api/schema/tables/{table}/columns/{Uri.EscapeDataString(column)}",
            new UpdateColumnApiRequest { Name = name, Type = type, Check = check, Version = current.GetProperty("version").GetInt32() },
            Ct);
    }

    private async Task<string?> CheckOfAsync(string table, string column)
    {
        var current = await _client.GetFromJsonAsync<JsonElement>($"/api/schema/tables/{table}", Ct);
        return current.GetProperty("columns").EnumerateArray()
            .Single(c => c.GetProperty("name").GetString() == column)
            .GetProperty("check").GetString();
    }

    private Task<HttpResponseMessage> InsertAsync(string table, Dictionary<string, object?> row) =>
        _client.PostAsJsonAsync($"/api/data/{table}", row, Ct);
}
