using MorphDB.Core.Abstractions;

namespace MorphDB.Npgsql.Infrastructure;

/// <summary>
/// The DDL locks of several tables, for a change that stores what names them. Taken in one order whatever order they are
/// given in, so two changes over the same tables do not each hold one and wait for the other, and once for a table given
/// twice: each lock is held by a connection of its own, so a second on the same table would wait for the first.
/// </summary>
internal sealed class TableDdlLocks : IAsyncDisposable
{
    private readonly Stack<IAsyncDisposable> _held = new();

    private TableDdlLocks()
    {
    }

    public static async Task<TableDdlLocks> AcquireAsync(
        IAdvisoryLockManager lockManager, IEnumerable<Guid> tableIds, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var locks = new TableDdlLocks();
        try
        {
            foreach (var tableId in new SortedSet<Guid>(tableIds))
                locks._held.Push(await lockManager.AcquireDdlLockAsync($"table:{tableId}", timeout, cancellationToken));
            return locks;
        }
        catch
        {
            await locks.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        while (_held.TryPop(out var held))
            await held.DisposeAsync();
    }
}
