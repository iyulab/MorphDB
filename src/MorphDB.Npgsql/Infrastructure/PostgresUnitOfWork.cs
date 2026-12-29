using MorphDB.Core.Abstractions;
using Npgsql;

namespace MorphDB.Npgsql.Infrastructure;

/// <summary>
/// A unit of work over one PostgreSQL connection and transaction, made ambient with
/// <see cref="ConnectionScope"/> so every component that leases a connection
/// (<see cref="MorphConnectionFactory.LeaseAsync"/>) runs in it. The connection is opened for the caller
/// on first use, so row-level security sees the same caller inside the unit as outside it.
/// </summary>
public sealed class PostgresUnitOfWorkFactory(MorphConnectionFactory connections) : IUnitOfWorkFactory
{
    /// <inheritdoc />
    public IUnitOfWork Begin()
    {
        if (ConnectionScope.HasScope)
        {
            return JoinedUnit.Instance;
        }

        var transaction = new UnitTransaction(connections);
        return new OwnedUnit(transaction, ConnectionScope.Begin(transaction));
    }

    /// <summary>
    /// Runs a write that is kept only when <paramref name="keep"/> accepts its result: in a transaction of its own, or,
    /// inside a unit of work, behind a savepoint of it — so a write that is not kept leaves nothing for the unit to commit.
    /// </summary>
    internal async Task<T> RunAsync<T>(Func<Task<T>> write, Func<T, bool> keep, CancellationToken cancellationToken)
    {
        if (ConnectionScope.Current is { } outer)
        {
            var (_, transaction) = await outer.OpenAsync(cancellationToken).ConfigureAwait(false);
            await transaction.SaveAsync(WriteSavepoint, cancellationToken).ConfigureAwait(false);
            var kept = false;
            try
            {
                var within = await write().ConfigureAwait(false);
                kept = keep(within);
                return within;
            }
            finally
            {
                // A connection that is gone has nothing to undo, and the failure that ended it is the one to report.
                if (transaction.Connection is { State: System.Data.ConnectionState.Open })
                {
                    if (!kept)
                    {
                        await transaction.RollbackAsync(WriteSavepoint, CancellationToken.None).ConfigureAwait(false);
                    }

                    await transaction.ReleaseAsync(WriteSavepoint, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }

        await using var unit = Begin();
        var result = await write().ConfigureAwait(false);
        if (keep(result))
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    private const string WriteSavepoint = "morphdb_write";

    private sealed class OwnedUnit(UnitTransaction transaction, IDisposable scope) : IUnitOfWork
    {
        public Task CommitAsync(CancellationToken cancellationToken = default) => transaction.CommitAsync(cancellationToken);

        // Not async: the scope is reset in the caller's flow, where Begin set it — reset inside an
        // awaited method, it would stay set for the caller.
        public ValueTask DisposeAsync()
        {
            scope.Dispose();
            return transaction.DisposeAsync();
        }
    }

    /// <summary>A unit begun inside another: the outer one commits or rolls back.</summary>
    private sealed class JoinedUnit : IUnitOfWork
    {
        public static readonly JoinedUnit Instance = new();

        public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>
/// The connection and transaction of one unit of work, opened on the first lease. The unit's statements
/// run one after another, as an Npgsql connection requires. The connection starts the unit with no
/// statement prepared (see <see cref="OpenAsync"/>).
/// </summary>
internal sealed class UnitTransaction(MorphConnectionFactory connections) : IAsyncDisposable
{
    private NpgsqlConnection? _connection;
    private NpgsqlTransaction? _transaction;
    private bool _committed;

    public async ValueTask<(NpgsqlConnection Connection, NpgsqlTransaction Transaction)> OpenAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_committed, this);
        if (_connection is null)
        {
            var connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // A statement this connection prepared earlier was planned against its tables' columns as they
                // were, and PostgreSQL refuses to run one whose result has changed shape since — inside a
                // transaction that refusal ends the whole unit. So the unit starts with nothing prepared: its
                // first statement over a table is planned against the table as it is, and from then on the
                // unit's own lock keeps the table from changing under it.
                connection.UnprepareAll();
                _transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            _connection = connection;
        }

        return (_connection, _transaction!);
    }

    public async Task CommitAsync(CancellationToken cancellationToken)
    {
        if (_transaction is not null)
        {
            await _transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        _committed = true;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_transaction is not null && !_committed)
            {
                await _transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            if (_transaction is not null)
            {
                await _transaction.DisposeAsync().ConfigureAwait(false);
            }

            if (_connection is not null)
            {
                await _connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
