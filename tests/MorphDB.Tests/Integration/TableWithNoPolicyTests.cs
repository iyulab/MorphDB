using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using MorphDB.Core.Abstractions;
using MorphDB.Core.Exceptions;
using MorphDB.Core.Models;
using MorphDB.Core.Security;
using MorphDB.Npgsql.Infrastructure;
using MorphDB.Npgsql.Repositories;
using MorphDB.Npgsql.Schema;
using MorphDB.Npgsql.Security;
using MorphDB.Tests.Fixtures;
using static MorphDB.Tests.Integration.RowLevelSecurityHarness;

namespace MorphDB.Tests.Integration;

/// <summary>
/// A table with no active row-level security policy is closed to a caller that came in with a
/// token: it reads no row of the table and writes none. PostgreSQL refuses it, not the code that
/// built the statement — a token's statement runs as a role that owns nothing, the table has
/// row-level security enabled and no policy to admit that role, from the moment it is created, and
/// from the next start for a table an earlier version created. Every other caller reads and writes
/// the table as its owner does, with every index, and a table with an active policy is decided by
/// its policies alone.
/// </summary>
[Collection("PostgreSQL")]
public class TableWithNoPolicyTests
{
    private readonly PostgresFixture _fixture;
    private readonly RowLevelSecurityHarness _rls;

    public TableWithNoPolicyTests(PostgresFixture fixture)
    {
        _fixture = fixture;
        _rls = new RowLevelSecurityHarness(fixture);
    }

    private static SecurityContext Token(Guid projectId, string userId) =>
        new() { ProjectId = projectId, UserId = userId, IsAuthenticated = true, Credential = CallerCredential.Token };

    /// <summary>An issued secret: authenticated, with a role, and subject to every policy.</summary>
    private static SecurityContext Secret(Guid projectId) =>
        new() { ProjectId = projectId, UserId = Guid.NewGuid().ToString(), Role = "reader", IsAuthenticated = true, Credential = CallerCredential.Secret };

    private async Task<TableMetadata> CreateTwoOwnersAsync()
    {
        var table = await _rls.CreateDocumentsAsync(Guid.NewGuid(), "nopol");
        await _rls.SeedAsync(table, new Dictionary<string, object?> { ["title"] = "a", ["owner"] = UserA });
        await _rls.SeedAsync(table, new Dictionary<string, object?> { ["title"] = "b", ["owner"] = UserB });
        return table;
    }

    private Task<long> CountAsync(TableMetadata table, SecurityContext? caller) =>
        As(caller, () => _rls.Data.Query(table.ProjectId).From(table.LogicalName).CountAsync());

    private async Task<List<string>> TitlesAsync(TableMetadata table, SecurityContext? caller) =>
        (await As(caller, () => _rls.Data.Query(table.ProjectId).From(table.LogicalName).SelectAll().ToListAsync()))
            .Select(r => (string)r["title"]!).Order().ToList();

    /// <summary>The table as a version that left a table with no policy alone created it.</summary>
    private async Task LeaveAsAnEarlierVersionDidAsync(TableMetadata table)
    {
        var state = await _rls.NativeStateAsync(table);
        var relation = $"\"{table.PhysicalName}\"";
        foreach (var policy in state.Names)
        {
            await _rls.ExecuteAsSystemAsync($"DROP POLICY \"{policy}\" ON {relation}");
        }

        await _rls.ExecuteAsSystemAsync($"ALTER TABLE {relation} NO FORCE ROW LEVEL SECURITY");
        await _rls.ExecuteAsSystemAsync($"ALTER TABLE {relation} DISABLE ROW LEVEL SECURITY");
        await _rls.ExecuteAsSystemAsync($"ALTER TABLE {relation} OWNER TO \"{TestPostgres.ServiceRole}\"");
        // Handing a table back takes the bypass role's rights over it along; an earlier version had granted them.
        await _rls.ExecuteAsSystemAsync($"GRANT SELECT, INSERT, UPDATE, DELETE ON {relation} TO \"{MorphConnectionFactory.DefaultBypassRole}\"");
    }

    // ---- a new table ---------------------------------------------------------------------------

    [Fact]
    public async Task A_new_table_reads_as_empty_to_a_token_and_in_full_to_every_other_caller()
    {
        var table = await CreateTwoOwnersAsync();

        (await _rls.NativeStateAsync(table)).ShouldBeAsATableWithNoPolicy();

        (await CountAsync(table, Token(table.ProjectId, UserA))).Should().Be(0, "a token reads no row of a table with no policy");
        (await CountAsync(table, Secret(table.ProjectId))).Should().Be(2, "an issued secret reads the table as before");
        (await CountAsync(table, SecurityContext.Service(table.ProjectId))).Should().Be(2, "a caller that bypasses row-level security does");
        (await CountAsync(table, User(table.ProjectId, UserA))).Should().Be(2, "an in-process caller no credential was checked for does");
        (await CountAsync(table, SecurityContext.Anonymous(table.ProjectId))).Should().Be(2, "a caller of a service that enforces no credential does");
        (await CountAsync(table, null)).Should().Be(2, "a statement with no caller at all does");
    }

    [Fact]
    public async Task A_token_writes_nothing_to_a_table_with_no_policy()
    {
        var table = await CreateTwoOwnersAsync();
        var token = Token(table.ProjectId, UserA);
        var existing = (Guid)(await As(SecurityContext.Service(table.ProjectId),
            () => _rls.Data.Query(table.ProjectId).From(table.LogicalName).SelectAll().ToListAsync()))
            .Single(r => (string)r["title"]! == "a")[SystemColumns.Id]!;

        var insert = () => As(token, () => _rls.Data.InsertAsync(
            table.ProjectId, table.LogicalName, new Dictionary<string, object?> { ["title"] = "c", ["owner"] = UserA }));
        (await insert.Should().ThrowAsync<ForbiddenException>()).Which.Message.Should().Contain(table.LogicalName);

        // The row is not there for the statement, so there is nothing to update or delete.
        var update = () => As(token, () => _rls.Data.UpdateAsync(
            table.ProjectId, table.LogicalName, existing, new Dictionary<string, object?> { ["title"] = "changed" }));
        await update.Should().ThrowAsync<NotFoundException>();
        (await As(token, () => _rls.Data.DeleteAsync(table.ProjectId, table.LogicalName, existing))).Should().BeFalse();

        (await TitlesAsync(table, SecurityContext.Service(table.ProjectId))).Should().Equal("a", "b");

        // A secret writes as before.
        var secret = Secret(table.ProjectId);
        await As(secret, () => _rls.Data.InsertAsync(
            table.ProjectId, table.LogicalName, new Dictionary<string, object?> { ["title"] = "c", ["owner"] = UserA }));
        await As(secret, () => _rls.Data.UpdateAsync(
            table.ProjectId, table.LogicalName, existing, new Dictionary<string, object?> { ["title"] = "a2" }));
        (await TitlesAsync(table, SecurityContext.Service(table.ProjectId))).Should().Equal("a2", "b", "c");
    }

    // ---- a policy's life ------------------------------------------------------------------------

    [Fact]
    public async Task The_first_policy_opens_the_table_to_a_token_as_far_as_the_policy_admits()
    {
        var table = await CreateTwoOwnersAsync();

        await _rls.CreatePolicyAsync(table, "owner = {{user_id}}");

        var state = await _rls.NativeStateAsync(table);
        state.Forced.Should().BeTrue("a table with a policy holds its owner to it");
        state.Names.Should().Contain(NativePolicyProjector.AllowPolicyName);
        (await TitlesAsync(table, Token(table.ProjectId, UserA))).Should().Equal("a");
        (await TitlesAsync(table, Token(table.ProjectId, UserB))).Should().Equal("b");
        (await CountAsync(table, Token(table.ProjectId, "nobody"))).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Taking_the_last_active_policy_away_closes_the_table_to_a_token_again(bool delete)
    {
        var table = await CreateTwoOwnersAsync();
        var policy = await _rls.CreatePolicyAsync(table, "owner = {{user_id}}");
        (await CountAsync(table, Token(table.ProjectId, UserA))).Should().Be(1);

        if (delete)
        {
            await _rls.Policies.DeletePolicyAsync(table.ProjectId, policy.Id, TestContext.Current.CancellationToken);
        }
        else
        {
            await _rls.Policies.UpdatePolicyAsync(table.ProjectId, policy.Id, new UpdatePolicyRequest { IsActive = false }, TestContext.Current.CancellationToken);
        }

        (await CountAsync(table, Token(table.ProjectId, UserA))).Should().Be(0,
            "a table whose last policy is gone has no policy, and is closed to a token like any other");
        (await CountAsync(table, Secret(table.ProjectId))).Should().Be(2);
        (await CountAsync(table, null)).Should().Be(2);

        (await _rls.NativeStateAsync(table)).ShouldBeAsATableWithNoPolicy();
    }

    /// <summary>
    /// The table is closed while it has no active policy at all. A policy for one command is a
    /// policy: it decides that command, and the commands it does not name are open to a token as
    /// they are to anyone.
    /// </summary>
    [Fact]
    public async Task A_policy_for_writes_alone_leaves_reads_open_to_a_token()
    {
        var table = await CreateTwoOwnersAsync();

        await _rls.CreatePolicyAsync(table, "owner = {{user_id}}", "inserts", PolicyType.Insert);

        (await CountAsync(table, Token(table.ProjectId, UserA))).Should().Be(2);
        var forSomeoneElse = () => As(Token(table.ProjectId, UserA), () => _rls.Data.InsertAsync(
            table.ProjectId, table.LogicalName, new Dictionary<string, object?> { ["title"] = "c", ["owner"] = UserB }));
        await forSomeoneElse.Should().ThrowAsync<ForbiddenException>();
    }

    // ---- start-up -------------------------------------------------------------------------------

    [Fact]
    public async Task Start_up_closes_a_table_an_earlier_version_created_and_leaves_its_rows_alone()
    {
        var table = await CreateTwoOwnersAsync();
        await LeaveAsAnEarlierVersionDidAsync(table);
        var before = await _rls.ScalarAsSystemAsync<string>(
            $"""SELECT string_agg(t::text, '|' ORDER BY t::text) FROM "{table.PhysicalName}" t""");
        (await _rls.NativeStateAsync(table)).Should().BeEquivalentTo(
            new { Enabled = false, Forced = false, Names = Array.Empty<string>(), Owner = TestPostgres.ServiceRole });
        (await CountAsync(table, Token(table.ProjectId, UserA))).Should().Be(2, "nothing closes the table yet");

        await _rls.StartUpAsync(NullLogger<PostgresSchemaLayerService>.Instance);

        (await CountAsync(table, Token(table.ProjectId, UserA))).Should().Be(0);
        (await CountAsync(table, Secret(table.ProjectId))).Should().Be(2);
        (await CountAsync(table, SecurityContext.Service(table.ProjectId))).Should().Be(2);
        (await CountAsync(table, null)).Should().Be(2);
        (await _rls.ScalarAsSystemAsync<string>(
            $"""SELECT string_agg(t::text, '|' ORDER BY t::text) FROM "{table.PhysicalName}" t""")).Should().Be(before);

        var state = await _rls.NativeStateAsync(table);
        state.ShouldBeAsATableWithNoPolicy();

        // A second start changes nothing, and reconciling the table issues no statement.
        await _rls.StartUpAsync(NullLogger<PostgresSchemaLayerService>.Instance);
        (await _rls.NativeStateAsync(table)).Should().BeEquivalentTo(state);
        var projector = new NativePolicyProjector(_fixture.Connections, new MetadataRepository(_fixture.Connections), NullLogger.Instance);
        (await projector.ReconcileAsync(table, TestContext.Current.CancellationToken)).Should().Be(0);
    }

    /// <summary>
    /// A table that was left forced with the permissive policy and nothing beside it — as a start
    /// interrupted half-way, or a hand at the database, could leave it — would show a token every
    /// row. Start-up takes both away.
    /// </summary>
    [Fact]
    public async Task Start_up_takes_the_permissive_policy_off_a_table_with_no_policy()
    {
        var table = await CreateTwoOwnersAsync();
        var relation = $"\"{table.PhysicalName}\"";
        await _rls.ExecuteAsSystemAsync($"ALTER TABLE {relation} FORCE ROW LEVEL SECURITY");
        await _rls.ExecuteAsSystemAsync(
            $"CREATE POLICY {NativePolicyProjector.AllowPolicyName} ON {relation} AS PERMISSIVE FOR ALL USING (true) WITH CHECK (true)");
        (await CountAsync(table, Token(table.ProjectId, UserA))).Should().Be(2, "the permissive policy admits everyone");

        await _rls.StartUpAsync(NullLogger<PostgresSchemaLayerService>.Instance);

        (await CountAsync(table, Token(table.ProjectId, UserA))).Should().Be(0);
        (await _rls.NativeStateAsync(table)).ShouldBeAsATableWithNoPolicy();
    }

    /// <summary>
    /// A table is handed to the bypass role as it is created, and where that role may not create in
    /// the table's schema yet it is granted that first. Two grants on one schema at the same moment
    /// fail each other in PostgreSQL, so tables created together must not each issue one.
    /// </summary>
    [Fact]
    public async Task Tables_created_at_the_same_moment_are_all_handed_to_the_bypass_role()
    {
        var bypass = MorphConnectionFactory.DefaultBypassRole;
        await _rls.ExecuteAsSystemAsync($"REVOKE CREATE ON SCHEMA public FROM \"{bypass}\"");
        try
        {
            var projectId = Guid.NewGuid();
            var tables = await Task.WhenAll(Enumerable.Range(0, 8).Select(n => _rls.Schema.CreateTableAsync(new CreateTableRequest
            {
                ProjectId = projectId,
                LogicalName = $"together_{n}_{Guid.NewGuid():N}"[..20],
                Columns = [new CreateColumnRequest { LogicalName = "title", DataType = MorphDataType.Text }]
            }, TestContext.Current.CancellationToken)));

            foreach (var table in tables)
            {
                (await _rls.NativeStateAsync(table)).ShouldBeAsATableWithNoPolicy();
            }
        }
        finally
        {
            await _rls.ExecuteAsSystemAsync($"GRANT CREATE ON SCHEMA public TO \"{bypass}\"");
        }
    }

    /// <summary>
    /// A policy someone else attached to the table is theirs: start-up leaves it where it is, and
    /// so does a stored policy that comes and goes.
    /// </summary>
    [Fact]
    public async Task A_policy_someone_else_attached_to_the_table_stays_through_start_up_and_a_policys_life()
    {
        var table = await CreateTwoOwnersAsync();
        await LeaveAsAnEarlierVersionDidAsync(table);
        var relation = $"\"{table.PhysicalName}\"";
        await _rls.ExecuteAsSystemAsync($"CREATE POLICY theirs ON {relation} AS PERMISSIVE FOR SELECT TO pg_monitor USING (false)");
        await _rls.ExecuteAsSystemAsync($"ALTER TABLE {relation} ENABLE ROW LEVEL SECURITY");

        await _rls.StartUpAsync(NullLogger<PostgresSchemaLayerService>.Instance);

        var state = await _rls.NativeStateAsync(table);
        state.Enabled.Should().BeTrue();
        state.Forced.Should().BeFalse();
        state.Names.Should().Equal("theirs");
        (await CountAsync(table, Token(table.ProjectId, UserA))).Should().Be(0);
        (await CountAsync(table, Secret(table.ProjectId))).Should().Be(2);

        await _rls.StartUpAsync(NullLogger<PostgresSchemaLayerService>.Instance);
        (await _rls.NativeStateAsync(table)).Should().BeEquivalentTo(state, "a second start changes nothing");

        var policy = await _rls.CreatePolicyAsync(table, "owner = {{user_id}}");
        await _rls.Policies.DeletePolicyAsync(table.ProjectId, policy.Id, TestContext.Current.CancellationToken);

        (await _rls.NativeStateAsync(table)).Names.Should().BeEquivalentTo(state.Names);
        (await CountAsync(table, Token(table.ProjectId, UserA))).Should().Be(0);
    }

    // ---- what reads the table for a caller ------------------------------------------------------

    [Fact]
    public async Task A_view_over_the_table_shows_a_token_nothing_until_the_table_has_a_policy()
    {
        var table = await CreateTwoOwnersAsync();
        var viewName = "nopol_view_" + Guid.NewGuid().ToString("N")[..8];
        await _rls.Views.CreateViewAsync(TitlesView(table.ProjectId, viewName, table.LogicalName, materialized: false), TestContext.Current.CancellationToken);

        async Task<List<string>> ReadAsync(SecurityContext? caller) =>
            (await As(caller, () => _rls.Views.QueryViewAsync(new ViewQueryRequest { ProjectId = table.ProjectId, ViewName = viewName })))
                .Data.Select(r => (string)r["title"]!).Order().ToList();

        (await ReadAsync(Token(table.ProjectId, UserA))).Should().BeEmpty();
        (await ReadAsync(Secret(table.ProjectId))).Should().Equal("a", "b");

        await _rls.CreatePolicyAsync(table, "owner = {{user_id}}");

        (await ReadAsync(Token(table.ProjectId, UserA))).Should().Equal("a");
    }

    /// <summary>
    /// A materialized view is a stored copy no policy filters, the table's own included. A token is
    /// refused the copy of a table it could not read; a table whose policies bind writes alone is
    /// read by a token in full, and so is a copy of it.
    /// </summary>
    [Fact]
    public async Task A_materialized_view_over_the_table_is_refused_to_a_token()
    {
        var table = await CreateTwoOwnersAsync();
        var viewName = "nopol_mview_" + Guid.NewGuid().ToString("N")[..8];
        await _rls.Views.CreateViewAsync(TitlesView(table.ProjectId, viewName, table.LogicalName, materialized: true), TestContext.Current.CancellationToken);
        var request = new ViewQueryRequest { ProjectId = table.ProjectId, ViewName = viewName };

        var asToken = () => As(Token(table.ProjectId, UserA), () => _rls.Views.QueryViewAsync(request));
        (await asToken.Should().ThrowAsync<ForbiddenException>()).Which.Message
            .Should().Contain(viewName).And.Contain(table.LogicalName);
        (await As(Secret(table.ProjectId), () => _rls.Views.QueryViewAsync(request))).Data.Should().HaveCount(2);
        (await As(null, () => _rls.Views.QueryViewAsync(request))).Data.Should().HaveCount(2);

        await _rls.CreatePolicyAsync(table, "owner = {{user_id}}", "inserts", PolicyType.Insert);

        (await As(Token(table.ProjectId, UserA), () => _rls.Views.QueryViewAsync(request))).Data.Should().HaveCount(2);
    }

    /// <summary>
    /// An export is carried out later, by a service with no caller, as the caller that requested it
    /// — a token still, when a token requested it.
    /// </summary>
    [Fact]
    public async Task An_export_a_token_requested_holds_no_row_of_the_table()
    {
        var table = await CreateTwoOwnersAsync();

        async Task<List<string>> ExportAsync(SecurityContext? requester)
        {
            var job = await As(requester, () => _rls.Bulk.StartCsvExportAsync(
                table.ProjectId, table.LogicalName, new CsvExportOptions { Columns = ["title"] }));
            return await As(null, () => _rls.RunExportJobAsync(job));
        }

        (await ExportAsync(Token(table.ProjectId, UserA))).Should().BeEmpty();
        (await ExportAsync(Secret(table.ProjectId))).Should().BeEquivalentTo("a", "b");
    }

    // ---- what the closure costs a caller it does not close the table to -----------------------

    /// <summary>
    /// A secret reads a table with no policy as the table's owner does, so PostgreSQL plans the read
    /// as it would with row-level security off. The comparison operators of <c>numeric</c> are the
    /// case that tells: PostgreSQL does not consider them leak-proof, and behind any policy at all an
    /// equality on an indexed decimal column is a filter over every row, and a range is estimated
    /// without the column's statistics.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_secret_reads_by_an_indexed_column_from_the_index_as_before(bool bypassing)
    {
        var table = await _rls.Schema.CreateTableAsync(new CreateTableRequest
        {
            ProjectId = Guid.NewGuid(),
            LogicalName = $"nopol_idx_{Guid.NewGuid():N}"[..18],
            Columns =
            [
                new CreateColumnRequest { LogicalName = "code", DataType = MorphDataType.Text, IsNullable = false, IsIndexed = true },
                new CreateColumnRequest { LogicalName = "amount", DataType = MorphDataType.Decimal, IsNullable = false, IsIndexed = true },
            ]
        }, TestContext.Current.CancellationToken);
        var code = table.Columns.Single(c => c.LogicalName == "code").PhysicalName;
        var amount = table.Columns.Single(c => c.LogicalName == "amount").PhysicalName;
        await _rls.ExecutePastPoliciesAsync(
            $"""
            INSERT INTO "{table.PhysicalName}" ("_id", "project_id", "{code}", "{amount}")
            SELECT gen_random_uuid(), '{table.ProjectId}', 'code-' || n, n + 0.5 FROM generate_series(1, 20000) n
            """);
        await _rls.ExecuteAsSystemAsync($"ANALYZE \"{table.PhysicalName}\"");
        var caller = bypassing ? SecurityContext.Service(table.ProjectId) : Secret(table.ProjectId);

        async Task<string> PlanAsync(string condition)
        {
            await using var connection = await As(caller, () => _fixture.Connections.OpenAsync(TestContext.Current.CancellationToken));
            return string.Join('\n', await connection.QueryAsync<string>(new CommandDefinition(
                $"""EXPLAIN (COSTS OFF) SELECT * FROM "{table.PhysicalName}" WHERE {condition} ORDER BY "_id" LIMIT 51""",
                cancellationToken: TestContext.Current.CancellationToken)));
        }

        var byText = await PlanAsync($"\"{code}\" = 'code-77'");
        byText.Should().Contain($"Index Cond: ({code} = 'code-77'::text)", byText);

        var byDecimal = await PlanAsync($"\"{amount}\" = 1234.5");
        byDecimal.Should().Contain($"Index Cond: ({amount} = 1234.5)", byDecimal);

        var byDecimalRange = await PlanAsync($"\"{amount}\" >= 19990");
        byDecimalRange.Should().Contain($"Index Cond: ({amount} >= '19990'::numeric)", byDecimalRange);
    }

    private static CreateViewRequest TitlesView(Guid projectId, string viewName, string tableName, bool materialized) => new()
    {
        ProjectId = projectId,
        Name = viewName,
        IsMaterialized = materialized,
        Definition = new ViewDefinition
        {
            BaseTable = tableName,
            Columns = [new ViewColumnSpec { Source = "title", Alias = "title" }]
        }
    };
}
