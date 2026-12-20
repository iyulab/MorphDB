using Dapper;
using MorphDB.Npgsql.Infrastructure;
using MorphDB.Npgsql.Security;
using MorphDB.Tests.Fixtures;
using Npgsql;

namespace MorphDB.Tests.Integration;

/// <summary>
/// A connection that keeps its statements prepared plans each against a table's columns as they were, and
/// PostgreSQL refuses to run one whose result changed shape ("cached plan must not change result type").
/// The pool forgets its prepared statements whenever the definition cache is cleared, so a table that
/// gained a column is read with it, not failed once per connection. That cannot reach a statement already
/// on its way, so a refused statement is also sent again where nothing is lost by it — outside a
/// transaction — and a unit of work begins with nothing prepared.
/// </summary>
[Collection("PostgreSQL")]
public class PreparedStatementInvalidationTests(PostgresFixture fixture)
{
    [Fact]
    public async Task A_prepared_read_fails_once_after_a_column_is_added_unless_the_pool_forgets_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var (dataSource, table) = await PreparedReadAsync(ct);
        await using (dataSource)
        {
            await AddColumnAsync(dataSource, table, ct);

            var stale = () => ReadColumnsAsync(dataSource, table, ct);
            (await stale.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.FeatureNotSupported,
                "this is the failure the pool's forgetting exists to prevent; if PostgreSQL stops raising it, the hook can go");
        }
    }

    [Fact]
    public async Task A_cleared_definition_cache_makes_the_pool_forget_its_prepared_statements()
    {
        var ct = TestContext.Current.CancellationToken;
        var (dataSource, table) = await PreparedReadAsync(ct);
        await using (dataSource)
        {
            var cache = new MetadataCache();
            cache.Cleared += dataSource.Clear;
            await AddColumnAsync(dataSource, table, ct);

            cache.Invalidate(Guid.NewGuid());

            (await ReadColumnsAsync(dataSource, table, ct)).Should().Be(2, "the read is prepared again, against the table as it is now");
        }
    }

    [Fact]
    public async Task A_statement_refused_for_its_stale_plan_is_sent_again_outside_a_transaction()
    {
        var ct = TestContext.Current.CancellationToken;
        var (dataSource, table) = await PreparedReadAsync(ct);
        await using (dataSource)
        {
            await AddColumnAsync(dataSource, table, ct);

            var columns = await StalePlan.RunAsync(() => ReadColumnsAsync(dataSource, table, ct));

            columns.Should().Be(2, "PostgreSQL ran nothing the first time, and the connection planned the read again");
        }
    }

    [Fact]
    public async Task Rows_read_as_they_arrive_are_asked_for_again_when_the_plan_was_stale()
    {
        var ct = TestContext.Current.CancellationToken;
        var (dataSource, table) = await PreparedReadAsync(ct);
        await using (dataSource)
        {
            var connections = new MorphConnectionFactory(dataSource, new SecurityContextAccessor());
            for (var i = 0; i < 3; i++)
            {
                (await StreamColumnsAsync(connections, table, ct)).Should().Be(1);
            }

            await AddColumnAsync(dataSource, table, ct);

            (await StreamColumnsAsync(connections, table, ct)).Should().Be(2);
        }
    }

    [Fact]
    public async Task A_unit_of_work_begins_with_nothing_prepared_so_a_changed_table_does_not_end_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var (dataSource, table) = await PreparedReadAsync(ct);
        await using (dataSource)
        {
            var connections = new MorphConnectionFactory(dataSource, new SecurityContextAccessor());
            await AddColumnAsync(dataSource, table, ct);

            await using var unit = new PostgresUnitOfWorkFactory(connections).Begin();
            await using var lease = await connections.LeaseAsync(ct);
            var first = await lease.RunAsync(async (db, tx) => ((IDictionary<string, object>)await db.QuerySingleAsync(
                new CommandDefinition($"SELECT * FROM {table} WHERE a = @a", new { a = 1 }, tx, cancellationToken: ct))).Count);
            var second = await lease.RunAsync((db, tx) => db.ExecuteScalarAsync<int>(
                new CommandDefinition($"SELECT count(*)::int FROM {table}", transaction: tx, cancellationToken: ct)));
            await unit.CommitAsync(ct);

            first.Should().Be(2, "the unit's first statement over the table is planned against the table as it is");
            second.Should().Be(1, "and the transaction is still alive after it");
        }
    }

    private static async Task<int> StreamColumnsAsync(MorphConnectionFactory connections, string table, CancellationToken ct)
    {
        await using var lease = await connections.LeaseAsync(ct);
        var columns = 0;
        await foreach (var row in lease.StreamAsync((db, tx) => db.QueryUnbufferedAsync<dynamic>($"SELECT * FROM {table} WHERE a = @a", new { a = 1 }, tx), ct))
        {
            columns = ((IDictionary<string, object>)row).Count;
        }

        return columns;
    }

    /// <summary>A pool of one connection that has prepared <c>SELECT *</c> over a new one-column table.</summary>
    private async Task<(NpgsqlDataSource DataSource, string Table)> PreparedReadAsync(CancellationToken ct)
    {
        var dataSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            MaxPoolSize = 1,
            MaxAutoPrepare = 10,
            AutoPrepareMinUsages = 2,
        });
        var table = $"prepared_{Guid.NewGuid():N}";
        await using (var connection = await dataSource.OpenConnectionAsync(ct))
        {
            await connection.ExecuteAsync($"CREATE TABLE {table} (a int); INSERT INTO {table} VALUES (1)");
        }

        for (var i = 0; i < 3; i++)
        {
            (await ReadColumnsAsync(dataSource, table, ct)).Should().Be(1);
        }

        return (dataSource, table);
    }

    private static async Task AddColumnAsync(NpgsqlDataSource dataSource, string table, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await connection.ExecuteAsync($"ALTER TABLE {table} ADD COLUMN b int");
    }

    private static async Task<int> ReadColumnsAsync(NpgsqlDataSource dataSource, string table, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        var row = await connection.QuerySingleAsync(new CommandDefinition($"SELECT * FROM {table} WHERE a = @a", new { a = 1 }, cancellationToken: ct));
        return ((IDictionary<string, object>)row).Count;
    }
}
