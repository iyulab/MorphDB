using Npgsql;

namespace MorphDB.Npgsql.Infrastructure;

/// <summary>
/// The unit of work (<see cref="PostgresUnitOfWorkFactory"/>) the current asynchronous flow is in, if any.
/// </summary>
internal static class ConnectionScope
{
    private static readonly AsyncLocal<UnitTransaction?> _current = new();

    public static UnitTransaction? Current => _current.Value;

    public static bool HasScope => _current.Value is not null;

    /// <summary>
    /// Makes <paramref name="transaction"/> ambient to the calling flow until the returned handle is
    /// disposed. Call it from the flow that will run the statements — set inside an awaited method, an
    /// <see cref="AsyncLocal{T}"/> value does not flow back out to the caller.
    /// </summary>
    public static IDisposable Begin(UnitTransaction transaction)
    {
        var previous = _current.Value;
        _current.Value = transaction;
        return new ScopeDisposable(previous);
    }

    private sealed class ScopeDisposable(UnitTransaction? previous) : IDisposable
    {
        public void Dispose() => _current.Value = previous;
    }
}

/// <summary>
/// Wraps a database connection that may be owned (new) or shared (from ConnectionScope).
/// Only disposes the connection if it was newly opened (owned).
/// </summary>
internal readonly struct ScopedConnection(NpgsqlConnection connection, NpgsqlTransaction? transaction, bool ownsConnection) : IAsyncDisposable
{
    public NpgsqlConnection Connection => connection;
    public NpgsqlTransaction? Transaction => transaction;

    /// <summary>
    /// Runs one statement over a table whose columns can change while the service runs. A connection keeps
    /// its most used statements prepared, each planned against the columns as they were, and PostgreSQL
    /// refuses to run one whose result has changed shape since. A refused statement ran nothing and the
    /// connection has forgotten its plan, so outside a transaction it is sent again and the caller never
    /// learns of it. Inside a unit of work the statement runs once: the unit begins with nothing prepared
    /// (<see cref="UnitTransaction"/>), and a table it has touched cannot change under it.
    /// </summary>
    public Task<T> RunAsync<T>(Func<NpgsqlConnection, NpgsqlTransaction?, Task<T>> statement)
    {
        var (on, within) = (connection, transaction);
        return within is null ? StalePlan.RunAsync(() => statement(on, null)) : statement(on, within);
    }

    /// <summary>
    /// <see cref="RunAsync{T}"/> for a statement whose rows are read as they arrive. PostgreSQL refuses a
    /// stale plan before it returns a row, so the statement is sent again only when none has been read.
    /// </summary>
    public async IAsyncEnumerable<T> StreamAsync<T>(
        Func<NpgsqlConnection, NpgsqlTransaction?, IAsyncEnumerable<T>> statement,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        for (var again = transaction is null; ; again = false)
        {
            var rows = statement(connection, transaction).GetAsyncEnumerator(cancellationToken);
            try
            {
                bool any;
                try
                {
                    any = await rows.MoveNextAsync().ConfigureAwait(false);
                }
                catch (PostgresException refused) when (again && StalePlan.Is(refused))
                {
                    continue;
                }

                while (any)
                {
                    yield return rows.Current;
                    any = await rows.MoveNextAsync().ConfigureAwait(false);
                }

                yield break;
            }
            finally
            {
                await rows.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        if (ownsConnection)
            return connection.DisposeAsync();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// PostgreSQL's refusal to run a prepared statement whose result changed shape after it was planned —
/// a column added to, dropped from or retyped in a table the statement returns with <c>*</c>.
/// </summary>
internal static class StalePlan
{
    // The routine that raises it, which is not translated; the message is, by the server's lc_messages.
    private const string Routine = "RevalidateCachedQuery";
    private const string Message = "cached plan must not change result type";

    public static bool Is(PostgresException refused)
        => refused.SqlState == PostgresErrorCodes.FeatureNotSupported
            && (refused.Routine == Routine || refused.MessageText == Message);

    /// <summary>
    /// Runs a statement that is in no transaction, and sends it again when PostgreSQL refused its plan as
    /// stale: the statement ran nothing, and Npgsql has dropped the plan from the connection, so the second
    /// send is planned against the table as it is now.
    /// </summary>
    public static async Task<T> RunAsync<T>(Func<Task<T>> statement)
    {
        try
        {
            return await statement().ConfigureAwait(false);
        }
        catch (PostgresException refused) when (Is(refused))
        {
            return await statement().ConfigureAwait(false);
        }
    }
}
