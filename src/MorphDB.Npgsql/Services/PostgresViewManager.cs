using System.Text.Json;
using Dapper;
using MorphDB.Core.Abstractions;
using MorphDB.Core.Exceptions;
using MorphDB.Core.Models;
using MorphDB.Npgsql.Ddl;
using MorphDB.Npgsql.Infrastructure;
using MorphDB.Npgsql.Query;
using MorphDB.Npgsql.Repositories;
using MorphDB.Npgsql.Security;
using Npgsql;

namespace MorphDB.Npgsql.Services;

/// <summary>
/// PostgreSQL implementation of view management with advisory lock protection.
/// Supports both regular views and materialized views.
/// </summary>
public sealed class PostgresViewManager : IViewManager
{
    private readonly MorphConnectionFactory _connections;
    private readonly IViewMetadataRepository _viewRepository;
    private readonly IMetadataRepository _metadataRepository;
    private readonly IAdvisoryLockManager _lockManager;
    private readonly INameHasher _nameHasher;
    private readonly IChangeLogger _changeLogger;
    private readonly SchemaManagerOptions _options;

    public PostgresViewManager(
        MorphConnectionFactory connections,
        IViewMetadataRepository viewRepository,
        IMetadataRepository metadataRepository,
        IAdvisoryLockManager lockManager,
        INameHasher nameHasher,
        IChangeLogger changeLogger,
        SchemaManagerOptions? options = null)
    {
        _connections = connections;
        _viewRepository = viewRepository;
        _metadataRepository = metadataRepository;
        _lockManager = lockManager;
        _nameHasher = nameHasher;
        _changeLogger = changeLogger;
        _options = options ?? new SchemaManagerOptions();
    }

    /// <summary>
    /// The physical name of a new view: made from its logical name, unless a view renamed since still has that one — a
    /// physical name is given once and a rename leaves it — and then from its id as well.
    /// </summary>
    private async Task<string> FreeViewNameAsync(Guid projectId, string logicalName, Guid viewId, CancellationToken cancellationToken)
    {
        var name = _nameHasher.GenerateViewName(projectId, logicalName);
        await using var connection = await _connections.OpenSystemAsync(cancellationToken);
        var taken = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM morphdb._morph_views WHERE physical_name = @Name AND is_active = true)",
            new { Name = name },
            cancellationToken: cancellationToken));
        return taken ? _nameHasher.GenerateViewName(projectId, $"{logicalName}:{viewId}") : name;
    }

    public async Task<ViewMetadata> CreateViewAsync(
        CreateViewRequest request,
        CancellationToken cancellationToken = default)
    {
        LogicalNameValidator.ValidateEntityName(request.Name, "View");

        var viewId = Guid.NewGuid();
        // Acquire advisory lock for DDL. It is held by name: the new view's id is known to nobody else, so a
        // lock on it would serialize nothing, and two requests for one name would build the same physical
        // view. The second waits here for the first and then finds the name taken.
        await using var lockHandle = await _lockManager.AcquireDdlLockAsync(
            $"view-name:{request.ProjectId:N}:{request.Name}",
            _options.LockTimeout,
            cancellationToken);

        // Check if view already exists
        var existing = await _viewRepository.GetViewByNameAsync(
            request.ProjectId, request.Name, cancellationToken);
        if (existing != null)
        {
            throw new DuplicateNameException("View", request.Name);
        }

        await using var viewsLock = await LockViewsAsync(request.ProjectId, request.Definition, [], cancellationToken);

        var physicalName = await FreeViewNameAsync(request.ProjectId, request.Name, viewId, cancellationToken);

        await using var tableLocks = await LockTablesAsync(request.ProjectId, request.Definition, [], cancellationToken);

        // Build the SELECT statement from view definition
        var queryBuilder = new ViewQueryBuilder(_metadataRepository, _viewRepository, request.ProjectId);
        var definition = await queryBuilder.WithColumnsAsync(request.Definition, cancellationToken);
        var selectStatement = await queryBuilder.BuildSelectStatementAsync(definition, cancellationToken);

        // Build view columns metadata from definition
        var columns = BuildViewColumns(viewId, definition);

        // Save view metadata
        var viewMetadata = new ViewMetadata
        {
            ViewId = viewId,
            ProjectId = request.ProjectId,
            LogicalName = request.Name,
            PhysicalName = physicalName,
            Definition = definition,
            IsMaterialized = request.IsMaterialized,
            RefreshPolicy = request.RefreshPolicy,
            RefreshSchedule = request.RefreshSchedule,
            IsStale = false,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            IsActive = true,
            Columns = columns
        };

        // The view in PostgreSQL, its description, its columns and the log entry are one change: a view
        // whose description cannot be written is not built.
        return await SchemaUnit.RunAsync(_connections, async (connection, transaction) =>
        {
            await AsInvalidDefinitionAsync(async () =>
            {
                if (request.IsMaterialized)
                {
                    await BuildMaterializedViewAsync(
                        connection, transaction, request.Name, physicalName, selectStatement, definition, replace: false, cancellationToken);
                }
                else
                {
                    await connection.ExecuteAsync(new CommandDefinition(
                        DdlBuilder.BuildCreateView(physicalName, selectStatement), transaction: transaction, cancellationToken: cancellationToken));
                }
            });

            var savedView = await _viewRepository.InsertViewAsync(viewMetadata, transaction, cancellationToken);

            // Save column metadata
            foreach (var column in columns)
            {
                await _viewRepository.InsertViewColumnAsync(column, transaction, cancellationToken);
            }

            // Log the change
            await _changeLogger.LogViewCreatedAsync(viewId, request.Name, transaction, cancellationToken);

            return savedView with { Columns = columns };
        }, cancellationToken);
    }

    public async Task<ViewMetadata?> GetViewAsync(
        Guid projectId,
        string logicalName,
        CancellationToken cancellationToken = default)
    {
        return await _viewRepository.GetViewByNameAsync(projectId, logicalName, cancellationToken);
    }

    public async Task<ViewMetadata?> GetViewByIdAsync(
        Guid viewId,
        CancellationToken cancellationToken = default)
    {
        return await _viewRepository.GetViewByIdAsync(viewId, cancellationToken);
    }

    public async Task<IReadOnlyList<ViewMetadata>> ListViewsAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        return await _viewRepository.ListViewsAsync(projectId, cancellationToken);
    }

    public async Task<ViewMetadata> UpdateViewAsync(
        UpdateViewRequest request,
        CancellationToken cancellationToken = default)
    {
        var view = await _viewRepository.GetViewByIdAsync(request.ViewId, cancellationToken);
        if (view == null)
        {
            throw new NotFoundException("View", request.ViewId.ToString());
        }

        // Acquire advisory lock for DDL
        await using var lockHandle = await _lockManager.AcquireDdlLockAsync(
            $"view:{request.ViewId}",
            _options.LockTimeout,
            cancellationToken);
        await using var viewsLock = view.IsMaterialized
            ? request.Definition is null ? null : await LockViewsAsync(view.ProjectId, request.Definition, view.Definition.Views, cancellationToken)
            : await LockViewsAsync(view.ProjectId, cancellationToken);

        // As it is now that nothing else changes it: which of its names stand for views may have been rewritten.
        view = await _viewRepository.GetViewByIdAsync(request.ViewId, cancellationToken)
            ?? throw new NotFoundException("View", request.ViewId.ToString());

        // A name another view has: said before anything is built, and again by the database's own uniqueness
        // if a view is being created under it at this moment.
        if (request.Name is not null && request.Name != view.LogicalName
            && await _viewRepository.GetViewByNameAsync(view.ProjectId, request.Name, cancellationToken) is { } taken
            && taken.ViewId != request.ViewId)
        {
            throw new DuplicateNameException("View", request.Name);
        }

        // If definition changed, recreate the view
        var definition = request.Definition;
        string? selectStatement = null;
        await using var tableLocks = request.Definition is null
            ? null
            : await LockTablesAsync(view.ProjectId, request.Definition, view.Definition.Views, cancellationToken);
        if (request.Definition != null)
        {
            var queryBuilder = new ViewQueryBuilder(_metadataRepository, _viewRepository, view.ProjectId, view.Definition.Views);
            definition = await queryBuilder.WithColumnsAsync(request.Definition, cancellationToken);
            await RefuseCycleAsync(view, definition, cancellationToken);
            selectStatement = await queryBuilder.BuildSelectStatementAsync(definition, cancellationToken);
        }

        // The view in PostgreSQL, its description and the log entry are one change: a view whose new
        // definition cannot be written down is as it was.
        await SchemaUnit.RunAsync(_connections, async (connection, transaction) =>
        {
            if (selectStatement is not null)
            {
                await AsInvalidDefinitionAsync(async () =>
                {
                    if (view.IsMaterialized)
                    {
                        // Drop and recreate materialized view (no CREATE OR REPLACE for mat views)
                        await BuildMaterializedViewAsync(
                            connection, transaction, view.LogicalName, view.PhysicalName, selectStatement, definition!, replace: true, cancellationToken);
                    }
                    else
                    {
                        await ViewReaders.ReplaceAsync(
                            connection, transaction, view.LogicalName, view.PhysicalName, selectStatement, cancellationToken);
                    }
                });
            }

            if (request.Name is not null && request.Name != view.LogicalName)
                await TableReferences.RenameAsync(connection, transaction, view, request.Name, cancellationToken);

            // Update metadata
            await _viewRepository.UpdateViewAsync(
                request.ViewId,
                request.Name,
                definition,
                request.RefreshPolicy,
                request.RefreshSchedule,
                request.Description,
                transaction,
                cancellationToken);

            // The columns a read of the view is checked against are those of the definition it now has.
            if (definition is not null)
            {
                await _viewRepository.DeleteViewColumnsAsync(request.ViewId, transaction, cancellationToken);
                foreach (var column in BuildViewColumns(request.ViewId, definition))
                    await _viewRepository.InsertViewColumnAsync(column, transaction, cancellationToken);
            }

            // Log the change
            await _changeLogger.LogViewUpdatedAsync(request.ViewId, request.Name, transaction, cancellationToken);
            return true;
        }, cancellationToken);

        return (await _viewRepository.GetViewByIdAsync(request.ViewId, cancellationToken))!;
    }

    public async Task DeleteViewAsync(
        Guid viewId,
        CancellationToken cancellationToken = default)
    {
        var view = await _viewRepository.GetViewByIdAsync(viewId, cancellationToken);
        if (view == null)
        {
            throw new NotFoundException("View", viewId.ToString());
        }

        // Acquire advisory lock for DDL
        await using var lockHandle = await _lockManager.AcquireDdlLockAsync(
            $"view:{viewId}",
            _options.LockTimeout,
            cancellationToken);
        await using var viewsLock = view.IsMaterialized ? null : await LockViewsAsync(view.ProjectId, cancellationToken);

        // The drop, the soft deletion and the log entry are one change: a view whose deletion cannot be
        // written down is still there.
        try
        {
            await SchemaUnit.RunAsync(_connections, async (connection, transaction) =>
            {
                // Drop the view from PostgreSQL
                var dropSql = view.IsMaterialized
                    ? DdlBuilder.BuildDropMaterializedView(view.PhysicalName)
                    : DdlBuilder.BuildDropView(view.PhysicalName);
                await connection.ExecuteAsync(new CommandDefinition(dropSql, transaction: transaction, cancellationToken: cancellationToken));

                // Soft delete metadata
                await _viewRepository.SoftDeleteViewAsync(viewId, transaction, cancellationToken);

                // Log the change
                await _changeLogger.LogViewDeletedAsync(viewId, view.LogicalName, transaction, cancellationToken);
                return true;
            }, cancellationToken);
        }
        catch (PostgresException pg) when (pg.SqlState == PostgresErrorCodes.DependentObjectsStillExist)
        {
            // Another view reads it, and the DROP carries no CASCADE: the caller changes or deletes that one first, and
            // is told which. (The failed change has been rolled back; they are read on a connection of their own.)
            await using var connection = await _connections.OpenSystemAsync(cancellationToken);
            throw await TableReferences.DeleteRefusalAsync(connection, view, cancellationToken);
        }
    }

    public async Task RefreshMaterializedViewAsync(
        Guid viewId,
        bool concurrent = false,
        CancellationToken cancellationToken = default)
    {
        var view = await _viewRepository.GetViewByIdAsync(viewId, cancellationToken);
        if (view == null)
        {
            throw new NotFoundException("View", viewId.ToString());
        }

        if (!view.IsMaterialized)
        {
            throw new InvalidOperationException($"View '{view.LogicalName}' is not a materialized view.");
        }

        ViewQueryBuilder.ValidateInlineExpressions(view.Definition);

        // Acquire advisory lock
        await using var lockHandle = await _lockManager.AcquireDdlLockAsync(
            $"view:refresh:{viewId}",
            _options.LockTimeout,
            cancellationToken);

        await using var connection = await _connections.OpenSystemAsync(cancellationToken);

        // A refresh copies the tables' rows again, as MorphDB itself and so past every policy. A
        // view an earlier version built over a table that has a policy is not filled a second time.
        await MaterializedViewPolicyGuard.EnsureReadsNoTableWithPolicyAsync(
            connection, transaction: null, view.LogicalName, view.PhysicalName, "refreshed", cancellationToken);

        // The database's own time, because what the view reads is stamped with it: with this process's, a change made
        // within the difference of the two clocks after a refresh was not seen. Taken before the copy, so that a change
        // made while it runs counts as later.
        var refreshTime = new DateTimeOffset(await connection.ExecuteScalarAsync<DateTime>(
            new CommandDefinition("SELECT clock_timestamp()", cancellationToken: cancellationToken)));

        // Refresh the materialized view
        var refreshSql = DdlBuilder.BuildRefreshMaterializedView(view.PhysicalName, concurrent: concurrent);
        await connection.ExecuteAsync(refreshSql);

        // Update refresh timestamp and clear stale status
        await _viewRepository.UpdateLastRefreshAsync(viewId, refreshTime, cancellationToken);
        await _viewRepository.UpdateStaleStatusAsync(viewId, false, cancellationToken);
    }

    public async Task<bool> IsMaterializedViewStaleAsync(
        Guid viewId,
        CancellationToken cancellationToken = default)
    {
        var view = await _viewRepository.GetViewByIdAsync(viewId, cancellationToken);
        if (view == null)
        {
            throw new NotFoundException("View", viewId.ToString());
        }

        if (!view.IsMaterialized)
        {
            return false; // Regular views are always "fresh"
        }

        // Check if any referenced tables have been modified since last refresh
        if (!view.LastRefreshedAt.HasValue)
        {
            return true; // Never refreshed
        }

        var lastRefresh = view.LastRefreshedAt.Value;

        if (!await ChangedSinceAsync(view.ProjectId, view.Definition, lastRefresh, cancellationToken))
        {
            return false;
        }

        await _viewRepository.UpdateStaleStatusAsync(viewId, true, cancellationToken);
        return true;
    }

    /// <summary>Whether a table or a view <paramref name="definition"/> reads, through another view too, is gone or has changed since.</summary>
    private async Task<bool> ChangedSinceAsync(
        Guid projectId, ViewDefinition definition, DateTimeOffset since, CancellationToken cancellationToken)
    {
        foreach (var name in Reads(definition))
        {
            if (definition.Views.Contains(name))
            {
                var read = await _viewRepository.GetViewByNameAsync(projectId, name, cancellationToken);
                if (read is null || read.UpdatedAt > since || await ChangedSinceAsync(projectId, read.Definition, since, cancellationToken))
                    return true;
            }
            else
            {
                var table = await _metadataRepository.GetTableByNameAsync(projectId, name, cancellationToken: cancellationToken);
                if (table is null || table.UpdatedAt > since)
                    return true;
            }
        }

        return false;
    }

    public async Task<ViewQueryResult> QueryViewAsync(
        ViewQueryRequest request,
        CancellationToken cancellationToken = default)
    {
        var view = await _viewRepository.GetViewByNameAsync(request.ProjectId, request.ViewName, cancellationToken);
        if (view == null)
        {
            throw new NotFoundException("View", request.ViewName);
        }

        ViewQueryBuilder.ValidateInlineExpressions(view.Definition);

        // Build query against the view
        var parameters = new UntypedParameters();
        var sql = BuildViewQuerySql(view, request, parameters);
        var countParameters = new UntypedParameters();
        var countSql = BuildViewCountSql(view, request, countParameters);

        await using var connection = await _connections.OpenAsync(cancellationToken);

        // A plain view is read through its tables' policies. A materialized view is a copy that no
        // policy filters, and neither creating one over a table with a policy nor adding a policy
        // under one is allowed — but a database an earlier version served may hold the pair, and
        // nothing kept in memory would know when another instance made or unmade it. So each read
        // of a materialized view asks the catalog, at the cost of one statement; a plain view asks
        // nothing.
        if (view.IsMaterialized)
        {
            await MaterializedViewPolicyGuard.EnsureReadsNoTableWithPolicyAsync(
                connection, transaction: null, view.LogicalName, view.PhysicalName, "read", cancellationToken);

            // Nor does the copy carry what closes a table with no policy to a token.
            await MaterializedViewPolicyGuard.EnsureReadsNoTableClosedToCallerAsync(
                connection, view.LogicalName, view.PhysicalName, _connections.TokenRole, cancellationToken);
        }

        // Execute data query
        IEnumerable<dynamic> data;
        try
        {
            // The view's own columns can change while the service runs — another instance redefining it — and
            // a statement this connection holds prepared against the view as it was is refused: sent again.
            data = await StalePlan.RunAsync(() => connection.QueryAsync<dynamic>(new CommandDefinition(sql, parameters, cancellationToken: cancellationToken)));
        }
        catch (PostgresException ex) when (IsDataException(ex) && request.Filters is { Count: > 0 })
        {
            throw await RefuseUnreadableFilterAsync(connection, view, request.Filters, ex, cancellationToken);
        }

        var results = data.Select(row => (IDictionary<string, object?>)row).ToList();

        // Execute count query
        var totalCount = await connection.ExecuteScalarAsync<long>(new CommandDefinition(countSql, countParameters, cancellationToken: cancellationToken));

        var hasMore = request.Skip.GetValueOrDefault(0) + request.Take.GetValueOrDefault(results.Count) < totalCount;

        return new ViewQueryResult
        {
            Data = results,
            TotalCount = totalCount,
            HasMore = hasMore,
            Metadata = view
        };
    }

    /// <summary>An error of the "data exception" class: a value the database could not read as the type it was compared with.</summary>
    private static bool IsDataException(PostgresException ex) => ex.SqlState is { } state && state.StartsWith("22", StringComparison.Ordinal);

    /// <summary>
    /// A view's columns take the type of what they select, so the database is the one that knows whether a value reads
    /// as a column's type: a value it refuses is the caller's mistake, and what is refused names the column — the one
    /// condition that fails on its own — like every other door's. Found by asking about each condition by itself, which
    /// costs a statement per condition and only on this path.
    /// </summary>
    private static async Task<Exception> RefuseUnreadableFilterAsync(
        NpgsqlConnection connection, ViewMetadata view, IReadOnlyList<ViewFilterSpec> filters, PostgresException cause, CancellationToken cancellationToken)
    {
        foreach (var filter in filters)
        {
            var parameters = new UntypedParameters();
            var probe = $"SELECT 1 FROM {DdlBuilder.QuoteIdentifier(view.PhysicalName)} WHERE {BuildFilterCondition(view, filter, parameters)} LIMIT 0";
            try
            {
                await connection.ExecuteAsync(new CommandDefinition(probe, parameters, cancellationToken: cancellationToken));
            }
            catch (PostgresException ex) when (IsDataException(ex))
            {
                var shown = filter.Value is System.Collections.IEnumerable list and not string
                    ? string.Join(", ", list.Cast<object?>())
                    : Convert.ToString(filter.Value, System.Globalization.CultureInfo.InvariantCulture);
                return new ValidationException(filter.Field, $"'{shown}' is not a value of the column's type.");
            }
        }

        return cause;
    }

    /// <summary>Runs the DDL that creates or replaces a view; a definition mistake is a 400 (see <see cref="DefinitionRefusal"/>).</summary>
    private static Task AsInvalidDefinitionAsync(Func<Task> build) =>
        DefinitionRefusal.AsInvalidExpressionAsync(
            "The view's definition",
            "every name in a join condition or column expression must be a column of the base table or of a joined table, "
            + "written as the table's own reads name it, and as table.column when it belongs to a joined table (each part may be quoted).",
            build);

    /// <summary>
    /// Creates a materialized view — in place of the one it has, when <paramref name="replace"/> —
    /// and fills it, unless it reads a table that has a row-level security policy.
    /// </summary>
    /// <remarks>
    /// On the transaction given: the view is created empty, PostgreSQL is asked what it reads, and only then
    /// is it filled. A refused view copies no row and leaves nothing behind, and the view it would
    /// have replaced is still there. Creating it also locks the tables it reads against the DDL
    /// that gives a table a policy until this transaction ends, so of a view and a policy created
    /// at the same moment the later one sees the earlier and is refused.
    /// </remarks>
    private static async Task BuildMaterializedViewAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string logicalName,
        string physicalName,
        string selectStatement,
        ViewDefinition definition,
        bool replace,
        CancellationToken cancellationToken)
    {
        async Task ExecuteAsync(string statement) => await connection.ExecuteAsync(
            new CommandDefinition(statement, transaction: transaction, cancellationToken: cancellationToken));

        if (replace)
        {
            await ExecuteAsync(DdlBuilder.BuildDropMaterializedView(physicalName));
        }

        await ExecuteAsync(DdlBuilder.BuildCreateMaterializedView(physicalName, selectStatement, withData: false));

        await MaterializedViewPolicyGuard.EnsureReadsNoTableWithPolicyAsync(
            connection, transaction, logicalName, physicalName, "created", cancellationToken);

        await ExecuteAsync(DdlBuilder.BuildRefreshMaterializedView(physicalName));

        // A unique index is what lets the view be refreshed CONCURRENTLY.
        var indexColumns = GetUniqueIndexColumns(definition);
        if (indexColumns.Count > 0)
        {
            await ExecuteAsync(DdlBuilder.BuildMaterializedViewUniqueIndex($"ux_{physicalName}", physicalName, indexColumns));
        }
    }

    private static string BuildViewQuerySql(ViewMetadata view, ViewQueryRequest request, UntypedParameters parameters)
    {
        var sb = new System.Text.StringBuilder();

        // SELECT
        sb.Append("SELECT ");
        if (request.Columns != null && request.Columns.Count > 0)
        {
            sb.Append(string.Join(", ", request.Columns.Select(c => DdlBuilder.QuoteIdentifier(ViewColumn(view, c, "select")))));
        }
        else
        {
            sb.Append('*');
        }

        // FROM
        sb.Append(" FROM ");
        sb.Append(DdlBuilder.QuoteIdentifier(view.PhysicalName));

        // WHERE (project isolation built into view)
        AppendWhere(sb, view, request, parameters);

        // ORDER BY
        if (request.OrderBy != null && request.OrderBy.Count > 0)
        {
            sb.Append(" ORDER BY ");
            var orderClauses = new List<string>();
            foreach (var order in request.OrderBy)
            {
                var direction = order.Descending ? " DESC" : " ASC";
                orderClauses.Add($"{DdlBuilder.QuoteIdentifier(ViewColumn(view, order.Column, "orderBy"))}{direction}");
            }
            sb.Append(string.Join(", ", orderClauses));
        }

        // LIMIT/OFFSET
        if (request.Take.HasValue)
        {
            sb.Append(System.Globalization.CultureInfo.InvariantCulture, $" LIMIT {request.Take.Value}");
        }
        if (request.Skip.HasValue)
        {
            sb.Append(System.Globalization.CultureInfo.InvariantCulture, $" OFFSET {request.Skip.Value}");
        }

        return sb.ToString();
    }

    private static string BuildViewCountSql(ViewMetadata view, ViewQueryRequest request, UntypedParameters parameters)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("SELECT COUNT(*) FROM ");
        sb.Append(DdlBuilder.QuoteIdentifier(view.PhysicalName));
        AppendWhere(sb, view, request, parameters);
        return sb.ToString();
    }

    private static void AppendWhere(System.Text.StringBuilder sb, ViewMetadata view, ViewQueryRequest request, UntypedParameters parameters)
    {
        if (request.Filters == null || request.Filters.Count == 0)
        {
            return;
        }

        sb.Append(" WHERE ");
        sb.Append(string.Join(" AND ", request.Filters.Select(f => BuildFilterCondition(view, f, parameters))));
    }

    /// <summary>
    /// A query-time condition on a view. Each operator means what it means on the data endpoint — the
    /// <c>contains</c> family matches its value literally and ignores case, <c>in</c> takes a list — and an
    /// operator the view cannot answer is refused rather than read as equality.
    /// </summary>
    private static string BuildFilterCondition(ViewMetadata view, ViewFilterSpec filter, UntypedParameters parameters)
    {
        var field = DdlBuilder.QuoteIdentifier(ViewColumn(view, filter.Field, "filter"));

        return filter.Operator switch
        {
            FilterOperator.Equals => $"{field} = {parameters.Add(filter.Value)}",
            FilterOperator.NotEquals => $"{field} <> {parameters.Add(filter.Value)}",
            FilterOperator.GreaterThan => $"{field} > {parameters.Add(filter.Value)}",
            FilterOperator.GreaterThanOrEquals => $"{field} >= {parameters.Add(filter.Value)}",
            FilterOperator.LessThan => $"{field} < {parameters.Add(filter.Value)}",
            FilterOperator.LessThanOrEquals => $"{field} <= {parameters.Add(filter.Value)}",
            FilterOperator.Like => $"{field} LIKE {parameters.Add(filter.Value)}",
            FilterOperator.NotLike => $"{field} NOT LIKE {parameters.Add(filter.Value)}",
            FilterOperator.ILike => $"{field} ILIKE {parameters.Add(filter.Value)}",
            FilterOperator.Contains => $"{field} ILIKE {parameters.Add(LikePattern.Contains(filter.Value))}",
            FilterOperator.StartsWith => $"{field} ILIKE {parameters.Add(LikePattern.StartsWith(filter.Value))}",
            FilterOperator.EndsWith => $"{field} ILIKE {parameters.Add(LikePattern.EndsWith(filter.Value))}",
            FilterOperator.In => ListCondition(field, "IN", "FALSE", filter.Value, parameters),
            FilterOperator.NotIn => ListCondition(field, "NOT IN", "TRUE", filter.Value, parameters),
            FilterOperator.IsNull => $"{field} IS NULL",
            FilterOperator.IsNotNull => $"{field} IS NOT NULL",
            _ => throw new ArgumentException($"Filter operator '{filter.Operator}' is not available on a view query."),
        };
    }

    /// <summary>An empty list matches nothing (<c>in</c>) or everything (<c>notin</c>), as on the data endpoint.</summary>
    private static string ListCondition(string field, string op, string whenEmpty, object? value, UntypedParameters parameters)
    {
        if (value is not System.Collections.IEnumerable list || value is string)
        {
            throw new ArgumentException("The values of in and notin are a list.");
        }

        var names = list.Cast<object?>().Select(parameters.Add).ToList();
        return names.Count == 0 ? whenEmpty : $"{field} {op} ({string.Join(", ", names)})";
    }

    /// <summary>
    /// A column the request names, checked against the view's columns so a misspelling is the caller's
    /// error, not a database error. A view whose columns were not recorded is passed through.
    /// </summary>
    private static string ViewColumn(ViewMetadata view, string name, string where)
    {
        if (view.Columns.Count > 0 && !view.Columns.Any(c => string.Equals(c.LogicalName, name, StringComparison.Ordinal)))
        {
            throw new ArgumentException($"View '{view.LogicalName}' has no column '{name}' ({where}).");
        }

        return name;
    }

    /// <summary>
    /// Filter values bound as parameters of unknown type, so PostgreSQL reads each the way it reads a
    /// quoted literal: as the type of the column it is compared with. A value reaches the server as its
    /// invariant text — <c>1.5</c>, an instant with its offset — whatever culture the service runs in.
    /// </summary>
    private sealed class UntypedParameters : SqlMapper.IDynamicParameters
    {
        private readonly List<(string Name, string? Text)> _values = [];

        public string Add(object? value)
        {
            var name = $"f{_values.Count}";
            // A JSON number goes as written; a CLR reading would round one with more digits than it keeps.
            _values.Add((name, value is JsonElement { ValueKind: JsonValueKind.Number } number
                ? number.GetRawText()
                : Text(JsonValueConverter.ToClrValue(value))));
            return "@" + name;
        }

        public void AddParameters(System.Data.IDbCommand command, SqlMapper.Identity identity)
        {
            var parameters = ((NpgsqlCommand)command).Parameters;
            foreach (var (name, text) in _values)
            {
                parameters.Add(new NpgsqlParameter(name, NpgsqlTypes.NpgsqlDbType.Unknown) { Value = (object?)text ?? DBNull.Value });
            }
        }

        private static string? Text(object? value) => value switch
        {
            null => null,
            string text => text,
            bool flag => flag ? "true" : "false",
            DateTimeOffset instant => instant.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            DateTime instant => instant.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            DateOnly day => day.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => value.ToString(),
        };
    }

    /// <summary>
    /// The DDL locks of the tables <paramref name="definition"/> reads, held until the view is committed: a table or a column
    /// renamed between the definition being translated and being stored would leave the view naming it by its old name. A
    /// rename ahead of this one is seen by the translation, which then refuses the name; one behind it finds the view.
    /// </summary>
    private async Task<TableDdlLocks> LockTablesAsync(
        Guid projectId, ViewDefinition definition, IReadOnlyList<string> views, CancellationToken cancellationToken)
    {
        var tables = new List<Guid>();
        foreach (var name in Reads(definition).Except(views, StringComparer.Ordinal))
        {
            // One that is not there is a view, or the translation's to refuse.
            if (await _metadataRepository.GetTableByNameAsync(projectId, name, cancellationToken: cancellationToken) is { } table)
                tables.Add(table.TableId);
        }

        return await TableDdlLocks.AcquireAsync(_lockManager, tables, _options.LockTimeout, cancellationToken);
    }

    /// <summary>
    /// The lock a view that reads a view is stored under, and a view another may read is changed, renamed or deleted under:
    /// one for the project. Of two such changes the later sees the earlier, so neither a name nor a column goes missing in
    /// between, and two views cannot each be made to read the other at the same moment.
    /// </summary>
    private Task<IAsyncDisposable> LockViewsAsync(Guid projectId, CancellationToken cancellationToken) =>
        _lockManager.AcquireDdlLockAsync($"views:{projectId:N}", _options.LockTimeout, cancellationToken);

    /// <summary>
    /// <see cref="LockViewsAsync(Guid, CancellationToken)"/> when <paramref name="definition"/> reads something that is not a
    /// table; a view over tables alone waits for no other view, however long that one takes to fill.
    /// </summary>
    private async Task<IAsyncDisposable?> LockViewsAsync(
        Guid projectId, ViewDefinition definition, IReadOnlyList<string> views, CancellationToken cancellationToken)
    {
        foreach (var name in Reads(definition))
        {
            if (views.Contains(name) || await _metadataRepository.GetTableByNameAsync(projectId, name, cancellationToken: cancellationToken) is null)
                return await LockViewsAsync(projectId, cancellationToken);
        }

        return null;
    }

    private static IEnumerable<string> Reads(ViewDefinition definition) =>
        definition.Joins.Select(j => j.Table).Prepend(definition.BaseTable).Distinct(StringComparer.Ordinal);

    /// <summary>Refuses a definition by which <paramref name="view"/> would read itself, saying through which views.</summary>
    private async Task RefuseCycleAsync(ViewMetadata view, ViewDefinition definition, CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var paths = new Stack<List<string>>(definition.Views.Select(name => (List<string>)[view.LogicalName, name]));
        while (paths.TryPop(out var path))
        {
            if (path[^1] == view.LogicalName)
            {
                throw new ValidationException(
                    definition.BaseTable == path[1] ? "baseTable" : "joins",
                    $"make the view read itself: {string.Join(" reads ", path.Select(name => $"'{name}'"))}.");
            }

            if (!seen.Add(path[^1]) || await _viewRepository.GetViewByNameAsync(view.ProjectId, path[^1], cancellationToken) is not { } read)
                continue;

            foreach (var name in read.Definition.Views)
                paths.Push([.. path, name]);
        }
    }

    private static List<ViewColumnMetadata> BuildViewColumns(Guid viewId, ViewDefinition definition)
    {
        var columns = new List<ViewColumnMetadata>();
        var ordinal = 1;

        foreach (var col in definition.Columns)
        {
            columns.Add(new ViewColumnMetadata
            {
                ColumnId = Guid.NewGuid(),
                ViewId = viewId,
                LogicalName = col.Alias,
                DataType = col.DataType ?? MorphDataType.Text,
                IsComputed = !string.IsNullOrEmpty(col.Expression),
                Expression = col.Expression,
                OrdinalPosition = ordinal++
            });
        }

        return columns;
    }

    /// <summary>
    /// Gets columns suitable for a unique index on a materialized view.
    /// Prefers _id column if available, otherwise uses all non-computed columns.
    /// This enables CONCURRENTLY refresh which requires a unique index on all columns.
    /// </summary>
    private static List<string> GetUniqueIndexColumns(ViewDefinition definition)
    {
        // Look for _id column first (most reliable unique identifier)
        var idColumn = definition.Columns.FirstOrDefault(c =>
            c.Alias.Equals("_id", StringComparison.OrdinalIgnoreCase) ||
            c.Source?.EndsWith("._id", StringComparison.OrdinalIgnoreCase) == true);

        if (idColumn != null)
        {
            return [idColumn.Alias];
        }

        // If no _id, look for any column that seems like a primary key
        var pkColumn = definition.Columns.FirstOrDefault(c =>
            c.Alias.EndsWith("_id", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrEmpty(c.Expression));

        if (pkColumn != null)
        {
            return [pkColumn.Alias];
        }

        // Fall back to all non-computed, non-aggregated columns
        var candidateColumns = definition.Columns
            .Where(c => string.IsNullOrEmpty(c.Expression) && c.Aggregation == null)
            .Select(c => c.Alias)
            .ToList();

        return candidateColumns;
    }
}
