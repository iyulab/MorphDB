using Npgsql;

namespace MorphDB.Npgsql.Infrastructure;

/// <summary>
/// Whether a failure says the database could not be reached or was going away, rather than that it
/// answered: a connection that could not be opened or broke, a pool with none to give, a server that is
/// starting up or shutting down, a session an administrator ended. Such a failure is neither the
/// request's fault nor a defect here, and a caller may try again.
/// </summary>
internal static class DatabaseUnavailable
{
    public static bool Is(Exception? exception) => exception switch
    {
        // What the server itself reports: connection exceptions (class 08), too many connections, and the
        // operator-intervention codes for a shutdown or a start-up in progress.
        PostgresException pg => pg.SqlState is PostgresErrorCodes.AdminShutdown
                or PostgresErrorCodes.CrashShutdown
                or PostgresErrorCodes.CannotConnectNow
                or PostgresErrorCodes.TooManyConnections
            || pg.SqlState.StartsWith("08", StringComparison.Ordinal),
        // A connection asked to run two commands at once is this service's own mistake, not an outage.
        NpgsqlOperationInProgressException => false,
        // Any other driver failure never reached an answer: the connection was refused, timed out or
        // was lost mid-conversation, or the pool was exhausted.
        NpgsqlException => true,
        _ => false,
    };
}
