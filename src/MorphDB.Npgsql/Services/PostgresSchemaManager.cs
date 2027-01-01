using System.Text.Json;
using Dapper;
using MorphDB.Core.Abstractions;
using MorphDB.Core.Exceptions;
using MorphDB.Core.Models;
using MorphDB.Npgsql.Ddl;
using MorphDB.Npgsql.Infrastructure;
using MorphDB.Npgsql.Repositories;
using MorphDB.Npgsql.Schema;
using MorphDB.Npgsql.Security;
using Npgsql;

namespace MorphDB.Npgsql.Services;

/// <summary>
/// PostgreSQL implementation of schema management with advisory lock protection.
/// </summary>
public sealed class PostgresSchemaManager : ISchemaManager
{
    private readonly MorphConnectionFactory _connections;
    private readonly IMetadataRepository _repository;
    private readonly IAdvisoryLockManager _lockManager;
    private readonly INameHasher _nameHasher;
    private readonly IChangeLogger _changeLogger;
    private readonly IProjectRepository _projectRepository;
    private readonly SchemaManagerOptions _options;

    private readonly ILookupResolver _lookupResolver;
    private readonly IRollupResolver _rollupResolver;
    private readonly IFormulaResolver _formulaResolver;

    private readonly MetadataCache? _metadataCache;

    public PostgresSchemaManager(
        MorphConnectionFactory connections,
        IMetadataRepository repository,
        IAdvisoryLockManager lockManager,
        INameHasher nameHasher,
        IChangeLogger changeLogger,
        IProjectRepository projectRepository,
        SchemaManagerOptions? options = null,
        MetadataCache? metadataCache = null)
    {
        _metadataCache = metadataCache;
        // The resolvers a read computes derived columns with — a declaration is checked by the same.
        _lookupResolver = new PostgresLookupResolver(repository);
        _rollupResolver = new PostgresRollupResolver(repository);
        _formulaResolver = new PostgresFormulaResolver();
        _connections = connections;
        _repository = repository;
        _lockManager = lockManager;
        _nameHasher = nameHasher;
        _changeLogger = changeLogger;
        _projectRepository = projectRepository;
        _options = options ?? new SchemaManagerOptions();
    }

    #region Table Operations

    public async Task<TableMetadata> CreateTableAsync(
        CreateTableRequest request,
        CancellationToken cancellationToken = default)
    {
        LogicalNameValidator.ValidateEntityName(request.LogicalName, "Table");
        EnsureColumnNamesDiffer(request.Columns);

        var tableId = Guid.NewGuid();

        // Acquire advisory lock for DDL. It is held by name: the new table's id is known to nobody else, so a
        // lock on it would serialize nothing, and two requests for one name would build the same physical
        // table. The second waits here for the first and then finds the name taken.
        await using var lockHandle = await _lockManager.AcquireDdlLockAsync(
            $"table-name:{request.ProjectId:N}:{request.LogicalName}",
            _options.LockTimeout,
            cancellationToken);

        await EnsureTableNameFreeAsync(request.ProjectId, request.LogicalName, cancellationToken);

        await using var targetLocks = await LockWithTargetsAsync(
            request.ProjectId, [], request.Columns.Select(c => (c.LookupConfig, c.RollupConfig)), cancellationToken);

        var plan = PlanTable(request, tableId, await FreeTableNameAsync(request.ProjectId, request.LogicalName, tableId, cancellationToken));
        return await InUnitAsync(
            (connection, transaction) => ApplyTableAsync(plan, connection, transaction, cancellationToken),
            cancellationToken);
    }

    /// <summary>
    /// A table is declared with each column once. A name given twice is a name that is taken — what adding a
    /// column that already exists answers, and by the same rule: names that differ only by case are one name.
    /// Left to PostgreSQL, the statement failed with the column's physical name in the error.
    /// </summary>
    /// <exception cref="DuplicateNameException">Two columns of the request have one name.</exception>
    private static void EnsureColumnNamesDiffer(IReadOnlyList<CreateColumnRequest> columns)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns)
        {
            if (!seen.Add(column.LogicalName))
            {
                throw new DuplicateNameException("Column", column.LogicalName);
            }
        }
    }

    /// <summary>
    /// The DDL locks of <paramref name="tableIds"/> and of the tables the lookups and rollups given read, held until they are
    /// stored: a target, or a column of it, renamed between a declaration being checked and being stored would leave the
    /// declaration with the old name. A target that is not there has nothing to lock.
    /// </summary>
    private async Task<TableDdlLocks> LockWithTargetsAsync(
        Guid projectId,
        IEnumerable<Guid> tableIds,
        IEnumerable<(LookupColumnConfig? Lookup, RollupColumnConfig? Rollup)> derived,
        CancellationToken cancellationToken)
    {
        var tables = tableIds.ToList();
        foreach (var name in derived.SelectMany(d => (string?[])[d.Lookup?.TargetTable, d.Rollup?.TargetTable]).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            if (await _repository.GetTableByNameAsync(projectId, name, cancellationToken: cancellationToken) is { } target)
                tables.Add(target.TableId);
        }

        return await TableDdlLocks.AcquireAsync(_lockManager, tables, _options.LockTimeout, cancellationToken);
    }

    private async Task EnsureTableNameFreeAsync(Guid projectId, string logicalName, CancellationToken cancellationToken)
    {
        var existing = await _repository.GetTableByNameAsync(projectId, logicalName, cancellationToken: cancellationToken);
        if (existing is not null)
        {
            throw new DuplicateNameException("Table", logicalName);
        }
    }

    /// <summary>
    /// The physical name of a new table: made from its logical name, unless a table renamed since still has that one — a
    /// physical name is given once and a rename leaves it — and then from its id as well.
    /// </summary>
    private async Task<string> FreeTableNameAsync(Guid projectId, string logicalName, Guid tableId, CancellationToken cancellationToken)
    {
        var name = _nameHasher.GenerateTableName(projectId, logicalName);
        await using var connection = await _connections.OpenSystemAsync(cancellationToken);
        var taken = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM morphdb._morph_tables WHERE physical_name = @Name AND is_active = true)",
            new { Name = name },
            cancellationToken: cancellationToken));
        return taken ? _nameHasher.GenerateTableName(projectId, $"{logicalName}:{tableId}") : name;
    }

    /// <summary>The physical name of a column added to <paramref name="table"/>, by the rule of <see cref="FreeTableNameAsync"/>.</summary>
    private string FreeColumnName(TableMetadata table, string logicalName, Guid columnId, bool isVirtual)
    {
        var name = isVirtual ? $"virtual_{logicalName}" : _nameHasher.GenerateColumnName(table.TableId, logicalName);
        if (table.Columns.All(c => c.PhysicalName != name))
            return name;

        return isVirtual ? $"virtual_{columnId:N}" : _nameHasher.GenerateColumnName(table.TableId, $"{logicalName}:{columnId}");
    }

    /// <summary>
    /// What a table is made of -- its description, its columns and the definitions the DDL builds them from --
    /// worked out from the request alone, before anything is written.
    /// </summary>
    private sealed record TablePlan(
        TableMetadata Table,
        List<ColumnMetadata> Columns,
        List<ColumnDefinition> ColumnDefinitions,
        SystemColumnOptions SystemColumns);

    private TablePlan PlanTable(CreateTableRequest request, Guid tableId, string physicalTableName)
    {
        // Build column metadata
        var columns = new List<ColumnMetadata>();
        var columnDefinitions = new List<ColumnDefinition>();
        var ordinal = 1;

        // Get system column options (defaults if not specified)
        var sysOpts = request.SystemColumns ?? new SystemColumnOptions();

        // Add Core system columns (always present, cannot be disabled)
        // _id: UUID v7 primary key (generated in application, not DB)
        var idColumn = CreateSystemColumn(tableId, SystemColumns.Id, MorphDataType.Uuid, ordinal++, isPrimaryKey: true);
        columns.Add(idColumn);
        columnDefinitions.Add(ColumnDefinition.FromMetadata(idColumn));

        // project_id: Internal column for multi-tenancy (not exposed to API)
        var projectColumn = CreateSystemColumn(tableId, SystemColumns.ProjectId, MorphDataType.Uuid, ordinal++);
        columns.Add(projectColumn);
        columnDefinitions.Add(ColumnDefinition.FromMetadata(projectColumn));

        // _created_at: Immutable creation timestamp
        var createdAtColumn = CreateSystemColumn(tableId, SystemColumns.CreatedAt, MorphDataType.CreatedTime, ordinal++);
        columns.Add(createdAtColumn);
        columnDefinitions.Add(ColumnDefinition.FromMetadata(createdAtColumn) with { DefaultExpression = "CURRENT_TIMESTAMP" });

        // _updated_at: Auto-updated modification timestamp
        var updatedAtColumn = CreateSystemColumn(tableId, SystemColumns.UpdatedAt, MorphDataType.ModifiedTime, ordinal++);
        columns.Add(updatedAtColumn);
        columnDefinitions.Add(ColumnDefinition.FromMetadata(updatedAtColumn) with { DefaultExpression = "CURRENT_TIMESTAMP" });

        // Add Standard columns based on options
        if (sysOpts.VersioningEnabled)
        {
            var versionColumn = CreateSystemColumn(tableId, SystemColumns.Version, MorphDataType.Integer, ordinal++);
            columns.Add(versionColumn);
            columnDefinitions.Add(ColumnDefinition.FromMetadata(versionColumn) with { DefaultExpression = "1" });
        }

        if (sysOpts.AuditFieldsEnabled)
        {
            var createdByColumn = CreateSystemColumn(tableId, SystemColumns.CreatedBy, MorphDataType.Text, ordinal++, isNullable: true);
            columns.Add(createdByColumn);
            columnDefinitions.Add(ColumnDefinition.FromMetadata(createdByColumn));

            var updatedByColumn = CreateSystemColumn(tableId, SystemColumns.UpdatedBy, MorphDataType.Text, ordinal++, isNullable: true);
            columns.Add(updatedByColumn);
            columnDefinitions.Add(ColumnDefinition.FromMetadata(updatedByColumn));
        }

        // Add Optional columns based on options
        if (sysOpts.SoftDeleteEnabled)
        {
            var deletedAtColumn = CreateSystemColumn(tableId, SystemColumns.DeletedAt, MorphDataType.DateTime, ordinal++, isNullable: true);
            columns.Add(deletedAtColumn);
            columnDefinitions.Add(ColumnDefinition.FromMetadata(deletedAtColumn));

            var deletedByColumn = CreateSystemColumn(tableId, SystemColumns.DeletedBy, MorphDataType.Text, ordinal++, isNullable: true);
            columns.Add(deletedByColumn);
            columnDefinitions.Add(ColumnDefinition.FromMetadata(deletedByColumn));
        }

        if (sysOpts.OwnershipEnabled)
        {
            var ownerColumn = CreateSystemColumn(tableId, SystemColumns.OwnerId, MorphDataType.Text, ordinal++, isNullable: true);
            columns.Add(ownerColumn);
            columnDefinitions.Add(ColumnDefinition.FromMetadata(ownerColumn));
        }

        if (sysOpts.HierarchyEnabled)
        {
            var parentColumn = CreateSystemColumn(tableId, SystemColumns.ParentId, MorphDataType.Uuid, ordinal++, isNullable: true);
            columns.Add(parentColumn);
            columnDefinitions.Add(ColumnDefinition.FromMetadata(parentColumn));

            var sortOrderColumn = CreateSystemColumn(tableId, SystemColumns.SortOrder, MorphDataType.Integer, ordinal++, isNullable: true);
            columns.Add(sortOrderColumn);
            columnDefinitions.Add(ColumnDefinition.FromMetadata(sortOrderColumn) with { DefaultExpression = "0" });
        }

        if (sysOpts.SourceTrackingEnabled)
        {
            var sourceIdColumn = CreateSystemColumn(tableId, SystemColumns.SourceId, MorphDataType.Text, ordinal++, isNullable: true);
            columns.Add(sourceIdColumn);
            columnDefinitions.Add(ColumnDefinition.FromMetadata(sourceIdColumn));
        }

        if (sysOpts.RowStateEnabled)
        {
            var rowStateColumn = CreateSystemColumn(tableId, SystemColumns.RowState, MorphDataType.Text, ordinal++, isNullable: true);
            columns.Add(rowStateColumn);
            columnDefinitions.Add(ColumnDefinition.FromMetadata(rowStateColumn) with { DefaultExpression = "'valid'" });

            var rowErrorsColumn = CreateSystemColumn(tableId, SystemColumns.RowErrors, MorphDataType.Json, ordinal++, isNullable: true);
            columns.Add(rowErrorsColumn);
            columnDefinitions.Add(ColumnDefinition.FromMetadata(rowErrorsColumn));
        }

        // Add user-defined columns
        foreach (var colReq in request.Columns)
        {
            LogicalNameValidator.ValidateColumnName(colReq.LogicalName);

            var columnId = Guid.NewGuid();

            // Check if this is a virtual column (lookup, rollup, formula)
            var isVirtualColumn = colReq.LookupConfig != null || colReq.RollupConfig != null || colReq.FormulaConfig != null;

            // Virtual columns don't have a physical column in the database
            var physicalColName = isVirtualColumn
                ? $"virtual_{colReq.LogicalName}"
                : _nameHasher.GenerateColumnName(tableId, colReq.LogicalName);

            var nativeType = isVirtualColumn
                ? "virtual"
                : TypeMapper.ToNativeType(colReq.DataType);

            var column = new ColumnMetadata
            {
                ColumnId = columnId,
                TableId = tableId,
                LogicalName = colReq.LogicalName,
                PhysicalName = physicalColName,
                DataType = colReq.DataType,
                NativeType = nativeType,
                IsNullable = colReq.IsNullable,
                IsUnique = colReq.IsUnique,
                IsPrimaryKey = colReq.IsPrimaryKey,
                IsIndexed = colReq.IsIndexed,
                DefaultValue = colReq.DefaultValue,
                CheckExpression = colReq.CheckExpression,
                OrdinalPosition = ordinal++,
                IsActive = true,
                LookupConfig = colReq.LookupConfig,
                RollupConfig = colReq.RollupConfig,
                FormulaConfig = colReq.FormulaConfig
            };

            columns.Add(column);

            // Only add physical columns to DDL
            if (!isVirtualColumn)
            {
                columnDefinitions.Add(ColumnDefinition.FromMetadata(column));
            }
        }

        // CHECK is a virtual constraint: the app-layer grammar is the single canon and nothing is
        // emitted into DDL (§3.10-C1). The declaration gate rejects what the evaluator cannot
        // enforce - a stored-but-unenforceable CHECK would constrain nothing, silently.
        foreach (var definition in columnDefinitions)
        {
            if (definition.CheckExpression is not null)
            {
                Infrastructure.CheckGrammar.EnsureDeclarable(definition.CheckExpression, columns.Select(c => (c.LogicalName, c.DataType)));
            }
        }

        // Serialize system column options into descriptor for persistence
        TableMetadataLimits.EnsureValid(request.Metadata);
        var descriptor = BuildDescriptor(sysOpts, request.Metadata);

        // Create table metadata with system column options
        var tableMetadata = new TableMetadata
        {
            TableId = tableId,
            ProjectId = request.ProjectId,
            LogicalName = request.LogicalName,
            PhysicalName = physicalTableName,
            SchemaVersion = 1,
            Descriptor = descriptor,
            Metadata = request.Metadata is { } given ? new Dictionary<string, string>(given, StringComparer.Ordinal) : new Dictionary<string, string>(),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            IsActive = true,
            Columns = columns,
            // Standard column options
            TimestampsEnabled = true, // Always enabled (Core)
            VersioningEnabled = sysOpts.VersioningEnabled,
            AuditFieldsEnabled = sysOpts.AuditFieldsEnabled,
            // Optional column options
            SoftDeleteEnabled = sysOpts.SoftDeleteEnabled,
            OwnershipEnabled = sysOpts.OwnershipEnabled,
            HierarchyEnabled = sysOpts.HierarchyEnabled,
            SourceTrackingEnabled = sysOpts.SourceTrackingEnabled,
            RowStateEnabled = sysOpts.RowStateEnabled
        };

        return new TablePlan(tableMetadata, columns, columnDefinitions, sysOpts);
    }

    /// <summary>
    /// Builds the physical table and writes everything that describes it, on the transaction given: the
    /// table does not exist for anyone until the description does, and neither exists if either fails.
    /// </summary>
    private async Task<TableMetadata> ApplyTableAsync(
        TablePlan plan,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var (tableMetadata, columns, columnDefinitions, sysOpts) = plan;
        var physicalTableName = tableMetadata.PhysicalName;
        var projectColumn = columns.First(c => c.LogicalName == SystemColumns.ProjectId);

        // Create physical table
        await ExecuteDdlAsync(connection, transaction, DdlBuilder.BuildCreateTable(physicalTableName, columnDefinitions), cancellationToken);

        // In the transaction that creates the table: a table with no row-level security policy is
        // closed to a caller authenticated by a token, and is never there without what closes it.
        await NativePolicyProjector.ProtectNewTableAsync(
            connection, transaction, physicalTableName, _connections.BypassRole, cancellationToken);

        if (sysOpts.SoftDeleteEnabled)
        {
            await ExecuteDdlAsync(connection, transaction, SoftDeleteReferences.BuildTrigger(physicalTableName), cancellationToken);
        }

        // Create project_id index for RLS performance
        await ExecuteDdlAsync(connection, transaction, DdlBuilder.BuildCreateIndex(new IndexDefinition
        {
            PhysicalName = $"idx_{physicalTableName}_project",
            TablePhysicalName = physicalTableName,
            Columns = [new IndexColumnInfo { ColumnId = projectColumn.ColumnId, LogicalName = projectColumn.LogicalName, PhysicalName = projectColumn.PhysicalName }],
            IndexType = IndexType.BTree
        }), cancellationToken);

        // Create unique/indexed columns
        foreach (var col in columns.Where(c => c.IsUnique && !c.IsPrimaryKey))
        {
            await ExecuteDdlAsync(connection, transaction, DdlBuilder.BuildAddUniqueConstraint(
                physicalTableName,
                $"uq_{physicalTableName}_{col.PhysicalName}",
                col.PhysicalName,
                overActiveRowsOnly: sysOpts.SoftDeleteEnabled), cancellationToken);
        }

        foreach (var col in columns.Where(c => c.IsIndexed && !c.IsPrimaryKey && !c.IsUnique))
        {
            await ExecuteDdlAsync(connection, transaction, DdlBuilder.BuildCreateIndex(new IndexDefinition
            {
                PhysicalName = $"idx_{physicalTableName}_{col.PhysicalName}",
                TablePhysicalName = physicalTableName,
                Columns = [new IndexColumnInfo { ColumnId = col.ColumnId, LogicalName = col.LogicalName, PhysicalName = col.PhysicalName }],
                IndexType = TypeMapper.GetRecommendedIndexType(col.DataType)
            }), cancellationToken);
        }

        // Lookup, rollup and formula columns are checked by planning the read that computes them,
        // before the table exists for anyone: one that cannot run refuses the whole declaration.
        await Query.TableSource.VerifyAsync(
            connection, transaction, tableMetadata, _lookupResolver, _rollupResolver, _formulaResolver, cancellationToken);

        // Insert metadata
        var insertedTable = await _repository.InsertTableAsync(tableMetadata, transaction, cancellationToken);
        foreach (var column in columns)
        {
            await _repository.InsertColumnAsync(column, transaction, cancellationToken);
        }

        // Log change
        await _changeLogger.LogChangeAsync(new SchemaChangeEntry
        {
            TableId = tableMetadata.TableId,
            Operation = SchemaOperation.CreateTable,
            SchemaVersion = 1,
            Changes = new
            {
                LogicalName = tableMetadata.LogicalName,
                ColumnCount = columns.Count
            }
        }, transaction, cancellationToken);

        // The inserted row read back carries everything the table was created with (its system
        // column options are restored from the descriptor); only the columns are inserted separately.
        return insertedTable with { Columns = columns };
    }

    /// <summary>
    /// Runs a schema change as one transaction (<see cref="SchemaUnit"/>) and, once it has committed,
    /// empties what is kept in memory.
    /// </summary>
    private async Task<T> InUnitAsync<T>(
        Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> change,
        CancellationToken cancellationToken)
    {
        var result = await SchemaUnit.RunAsync(_connections, change, cancellationToken);

        // Committed: only now can anyone else see the change, so only now is what is kept in memory out of date.
        _repository.InvalidateCache();
        return result;
    }

    /// <inheritdoc cref="InUnitAsync{T}"/>
    private async Task InUnitAsync(
        Func<NpgsqlConnection, NpgsqlTransaction, Task> change,
        CancellationToken cancellationToken) =>
        await InUnitAsync<bool>(
            async (connection, transaction) =>
            {
                await change(connection, transaction);
                return true;
            },
            cancellationToken);

    /// <summary>
    /// One DDL statement of a schema change. What PostgreSQL refuses is reported as the change's failure;
    /// a deadlock or a serialization failure is left as it is for <see cref="InUnitAsync{T}"/> to run again.
    /// </summary>
    private static async Task ExecuteDdlAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(sql, transaction: transaction, cancellationToken: cancellationToken));
        }
        catch (PostgresException ex) when (ex.SqlState is not (PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure))
        {
            throw new SchemaException("DDL_EXECUTION_FAILED", $"DDL execution failed: {ex.MessageText}", ex);
        }
    }

    public async Task<TableMetadata?> GetTableAsync(
        Guid projectId,
        string logicalName,
        CancellationToken cancellationToken = default)
    {
        return await _repository.GetTableByNameAsync(projectId, logicalName, includeColumns: true, cancellationToken);
    }

    public async Task<TableMetadata?> GetTableByIdAsync(
        Guid tableId,
        CancellationToken cancellationToken = default)
    {
        return await _repository.GetTableByIdAsync(tableId, includeColumns: true, cancellationToken);
    }

    public async Task<IReadOnlyList<TableMetadata>> ListTablesAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        return await _repository.ListTablesAsync(projectId, includeColumns: true, cancellationToken);
    }

    public async Task<TableMetadata> UpdateTableAsync(
        UpdateTableRequest request,
        CancellationToken cancellationToken = default)
    {
        var table = await _repository.GetTableByIdAsync(request.TableId, cancellationToken: cancellationToken)
            ?? throw new TableNotFoundException(request.TableId.ToString());

        // Acquire advisory lock. The version is checked under it: of two requests that saw the same version
        // the one that gets the lock second finds it moved, and is refused rather than applied on top.
        await using var lockHandle = await _lockManager.AcquireDdlLockAsync(
            $"table:{request.TableId}",
            _options.LockTimeout,
            cancellationToken);

        // Optimistic concurrency check
        var currentVersion = await _repository.GetCurrentVersionAsync(request.TableId, cancellationToken: cancellationToken);
        if (currentVersion != request.ExpectedVersion)
        {
            throw new SchemaVersionConflictException(request.ExpectedVersion, currentVersion);
        }

        // As it is now: a rename ahead of this one has given the table, or a column of it, another name.
        table = await _repository.GetTableByIdAsync(request.TableId, includeColumns: true, cancellationToken)
            ?? throw new TableNotFoundException(request.TableId.ToString());

        // Validate new name if provided
        if (request.LogicalName is not null)
        {
            LogicalNameValidator.ValidateEntityName(request.LogicalName, "Table");

            // Check for duplicate name
            var existing = await _repository.GetTableByNameAsync(table.ProjectId, request.LogicalName, cancellationToken: cancellationToken);
            if (existing is not null && existing.TableId != request.TableId)
            {
                throw new DuplicateNameException("Table", request.LogicalName);
            }
        }

        var newVersion = currentVersion + 1;

        // The new name, every lookup, rollup and view that names the table, and the log entry are one change.
        await InUnitAsync(async (connection, transaction) =>
        {
            if (request.LogicalName is not null && request.LogicalName != table.LogicalName)
                await TableReferences.RenameAsync(connection, transaction, table, request.LogicalName, cancellationToken);

            await _repository.UpdateTableAsync(request.TableId, request.LogicalName, newVersion, transaction, cancellationToken);

            // Log change
            await _changeLogger.LogChangeAsync(new SchemaChangeEntry
            {
                TableId = request.TableId,
                Operation = SchemaOperation.UpdateTable,
                SchemaVersion = newVersion,
                Changes = new
                {
                    OldLogicalName = table.LogicalName,
                    NewLogicalName = request.LogicalName ?? table.LogicalName
                }
            }, transaction, cancellationToken);
        }, cancellationToken);

        return (await _repository.GetTableByIdAsync(request.TableId, includeColumns: true, cancellationToken))!;
    }

    public async Task DeleteTableAsync(
        Guid tableId,
        CancellationToken cancellationToken = default)
    {
        var table = await _repository.GetTableByIdAsync(tableId, cancellationToken: cancellationToken)
            ?? throw new TableNotFoundException(tableId.ToString());

        // Acquire advisory lock
        await using var lockHandle = await _lockManager.AcquireDdlLockAsync(
            $"table:{tableId}",
            _options.LockTimeout,
            cancellationToken);

        var currentVersion = await _repository.GetCurrentVersionAsync(tableId, cancellationToken: cancellationToken);

        try
        {
            // The physical table, the table's description and the log entry are one change: a table whose
            // deletion cannot be written down is still there.
            await InUnitAsync(async (connection, transaction) =>
            {
                var dropTableSql = DdlBuilder.BuildDropTable(table.PhysicalName);
                await connection.ExecuteAsync(new CommandDefinition(dropTableSql, transaction: transaction, cancellationToken: cancellationToken));

                // Soft delete metadata
                await _repository.SoftDeleteTableAsync(tableId, transaction, cancellationToken);

                // Log change
                await _changeLogger.LogChangeAsync(new SchemaChangeEntry
                {
                    TableId = tableId,
                    Operation = SchemaOperation.DeleteTable,
                    SchemaVersion = currentVersion,
                    Changes = new
                    {
                        LogicalName = table.LogicalName
                    }
                }, transaction, cancellationToken);
            }, cancellationToken);
        }
        catch (PostgresException pg) when (pg.SqlState == PostgresErrorCodes.DependentObjectsStillExist)
        {
            // A relation pointing at this table is a foreign key on the other table, a view reads it, and the
            // DROP carries no CASCADE — deliberately, since tearing down another table's constraint or a view
            // is not something a delete of this one should decide. The caller removes them first, and is told which.
            // (The failed change has been rolled back; they are read on a connection of their own.)
            await using var connection = await _connections.OpenSystemAsync(cancellationToken);
            throw await TableReferences.DeleteRefusalAsync(connection, table, cancellationToken);
        }
    }

    #endregion

    #region Column Operations

    public async Task<ColumnMetadata> AddColumnAsync(
        AddColumnRequest request,
        CancellationToken cancellationToken = default)
    {
        LogicalNameValidator.ValidateColumnName(request.LogicalName);

        var table = await _repository.GetTableByIdAsync(request.TableId, includeColumns: true, cancellationToken)
            ?? throw new TableNotFoundException(request.TableId.ToString());

        // Check for duplicate column name
        if (table.Columns.Any(c => c.LogicalName.Equals(request.LogicalName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new DuplicateNameException("Column", request.LogicalName);
        }

        // Optimistic concurrency check. Unlike an update, it is not repeated under the lock below: two columns
        // added at the same moment are both wanted, and a caller that read the version just before it
        // asked (as the REST layer does) must not be refused for the other's addition.
        var currentVersion = await _repository.GetCurrentVersionAsync(request.TableId, cancellationToken: cancellationToken);
        if (currentVersion != request.ExpectedVersion)
        {
            throw new SchemaVersionConflictException(request.ExpectedVersion, currentVersion);
        }

        // Acquire advisory lock
        await using var locks = await LockWithTargetsAsync(
            table.ProjectId, [request.TableId], [(request.LookupConfig, request.RollupConfig)], cancellationToken);

        // What the first read saw may be out of date: a request ahead of this one for the same table commits
        // before the lock is let go. The name is checked again against the table as it is now, so a retry
        // that overlaps its own first attempt is told the name is taken rather than what PostgreSQL said.
        table = await _repository.GetTableByIdAsync(request.TableId, includeColumns: true, cancellationToken)
            ?? throw new TableNotFoundException(request.TableId.ToString());
        if (table.Columns.Any(c => c.LogicalName.Equals(request.LogicalName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new DuplicateNameException("Column", request.LogicalName);
        }

        // A policy that already uses the new name for a function or a keyword would read it as this
        // column once it exists — whatever kind of column it is. Held until the column is in
        // metadata, so a policy written meanwhile is checked against the table with the column.
        await using var policyConnection = await _connections.OpenSystemAsync(cancellationToken);
        await using var policyLock = await NativePolicyProjector.LockAsync(policyConnection, table, cancellationToken);
        NativePolicyProjector.EnsureNameUnused(
            await NativePolicyProjector.LoadStoredAsync(policyConnection, table.TableId, cancellationToken),
            request.LogicalName,
            $"Column '{request.LogicalName}' cannot be added to table '{table.LogicalName}'");

        var columnId = Guid.NewGuid();
        var ordinalPosition = await _repository.GetNextOrdinalPositionAsync(request.TableId, cancellationToken);

        // Check if this is a virtual column (lookup, rollup, formula)
        var isVirtualColumn = request.LookupConfig != null || request.RollupConfig != null || request.FormulaConfig != null;

        // Virtual columns don't have a physical column in the database
        var physicalColName = FreeColumnName(table, request.LogicalName, columnId, isVirtualColumn);

        var nativeType = isVirtualColumn
            ? "virtual"
            : TypeMapper.ToNativeType(request.DataType);

        var column = new ColumnMetadata
        {
            ColumnId = columnId,
            TableId = request.TableId,
            LogicalName = request.LogicalName,
            PhysicalName = physicalColName,
            DataType = request.DataType,
            NativeType = nativeType,
            IsNullable = request.IsNullable,
            IsUnique = request.IsUnique,
            IsIndexed = request.IsIndexed,
            DefaultValue = request.DefaultValue,
            CheckExpression = request.CheckExpression,
            OrdinalPosition = ordinalPosition,
            IsActive = true,
            LookupConfig = request.LookupConfig,
            RollupConfig = request.RollupConfig,
            FormulaConfig = request.FormulaConfig
        };

        // Only a physical column has DDL
        ColumnDefinition? columnDef = null;
        if (!isVirtualColumn)
        {
            columnDef = ColumnDefinition.FromMetadata(column);

            // Virtual constraint: declaration gate only, nothing reaches DDL (see CreateTableAsync).
            if (columnDef.CheckExpression is not null)
            {
                Infrastructure.CheckGrammar.EnsureDeclarable(
                    columnDef.CheckExpression,
                    table.Columns.Select(c => (c.LogicalName, c.DataType)).Append((request.LogicalName, request.DataType)));
            }
        }

        // The physical column, its description, the version the table moves to and the log entry are one
        // change: a column added whose description cannot be written is taken back with it.
        return await InUnitAsync(async (connection, transaction) =>
        {
            if (columnDef is not null)
            {
                await ExecuteDdlAsync(connection, transaction, DdlBuilder.BuildAddColumn(table.PhysicalName, columnDef), cancellationToken);

                if (request.IsUnique)
                {
                    await ExecuteDdlAsync(connection, transaction, DdlBuilder.BuildAddUniqueConstraint(
                        table.PhysicalName,
                        $"uq_{table.PhysicalName}_{physicalColName}",
                        physicalColName,
                        overActiveRowsOnly: table.SoftDeleteEnabled), cancellationToken);
                }

                if (request.IsIndexed && !request.IsUnique)
                {
                    await ExecuteDdlAsync(connection, transaction, DdlBuilder.BuildCreateIndex(new IndexDefinition
                    {
                        PhysicalName = $"idx_{table.PhysicalName}_{physicalColName}",
                        TablePhysicalName = table.PhysicalName,
                        Columns = [new IndexColumnInfo { ColumnId = columnId, LogicalName = request.LogicalName, PhysicalName = physicalColName }],
                        IndexType = TypeMapper.GetRecommendedIndexType(request.DataType)
                    }), cancellationToken);
                }
            }
            else
            {
                // Checked by planning the read that would compute it, with the column in place.
                var declared = table with { Columns = [.. table.Columns, column] };
                await Query.TableSource.VerifyAsync(
                    connection, transaction, declared, _lookupResolver, _rollupResolver, _formulaResolver, cancellationToken);
            }

            // Insert metadata and increment version
            var insertedColumn = await _repository.InsertColumnAsync(column, transaction, cancellationToken);
            await _repository.IncrementVersionAsync(request.TableId, transaction, cancellationToken);

            // Log change
            await _changeLogger.LogChangeAsync(new SchemaChangeEntry
            {
                TableId = request.TableId,
                Operation = SchemaOperation.AddColumn,
                SchemaVersion = currentVersion + 1,
                Changes = new
                {
                    ColumnId = insertedColumn.ColumnId,
                    column.LogicalName,
                    DataType = request.DataType.ToString(),
                    IsVirtual = isVirtualColumn
                }
            }, transaction, cancellationToken);

            return insertedColumn;
        }, cancellationToken);
    }

    private static bool IsPersonColumnCatchingUp(ColumnMetadata column, UpdateColumnRequest request) =>
        SystemColumns.RecordsAPerson(column.LogicalName)
        && column.DataType == MorphDataType.Uuid
        && request.DataType == MorphDataType.Text
        && request.IsNullable is null
        && request.IsUnique is null;

    public async Task<ColumnMetadata> UpdateColumnAsync(
        UpdateColumnRequest request,
        CancellationToken cancellationToken = default)
    {
        var column = await _repository.GetColumnByIdAsync(request.ColumnId, cancellationToken)
            ?? throw new ColumnNotFoundException("unknown", request.ColumnId.ToString());

        // System columns cannot have type/constraint changes. The one change they take is the one that lets a table made
        // before a person's id could be any string catch up with a table made now: a column that records a person,
        // holding a uuid, becomes text — nothing else about it changes.
        if (column.IsSystemColumn &&
            (request.DataType.HasValue || request.IsNullable.HasValue || request.IsUnique.HasValue) &&
            !IsPersonColumnCatchingUp(column, request))
        {
            throw new SchemaException("SYSTEM_COLUMN", "System columns cannot be modified");
        }

        // Validate new name if provided
        if (request.LogicalName is not null)
        {
            LogicalNameValidator.ValidateColumnName(request.LogicalName);

            // Check for duplicate name in same table
            var columns = await _repository.GetColumnsByTableIdAsync(column.TableId, cancellationToken);
            if (columns.Any(c => c.ColumnId != request.ColumnId &&
                c.LogicalName.Equals(request.LogicalName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new DuplicateNameException("Column", request.LogicalName);
            }
        }

        // Acquire advisory lock. The version is checked under it: of two requests that saw the same version
        // the one that gets the lock second finds it moved, and is refused rather than applied on top.
        await using var lockHandle = await _lockManager.AcquireDdlLockAsync(
            $"table:{column.TableId}",
            _options.LockTimeout,
            cancellationToken);

        // Optimistic concurrency check
        var currentVersion = await _repository.GetCurrentVersionAsync(column.TableId, cancellationToken: cancellationToken);
        if (currentVersion != request.ExpectedVersion)
        {
            throw new SchemaVersionConflictException(request.ExpectedVersion, currentVersion);
        }

        var renamesLogically = request.LogicalName is not null && request.LogicalName != column.LogicalName;
        var hasDdlChanges = request.DataType.HasValue || request.IsNullable.HasValue ||
                            request.IsUnique.HasValue || request.CheckExpression is not null;

        TableMetadata? table = null;
        if (renamesLogically || hasDdlChanges)
        {
            table = await _repository.GetTableByIdAsync(column.TableId, includeColumns: true, cancellationToken)
                ?? throw new TableNotFoundException(column.TableId.ToString());
        }

        // The same declaration gate a new column passes: a blank expression clears the check. A new type is read by every
        // CHECK that stays: the column's own, and each other column's that names it — a CHECK the new type cannot hold
        // would otherwise stay stored and constrain nothing.
        if (hasDdlChanges)
        {
            var after = table!.Columns.Where(c => c.ColumnId != column.ColumnId)
                .Select(c => (c.LogicalName, c.DataType))
                .Append((request.LogicalName ?? column.LogicalName, request.DataType ?? column.DataType))
                .ToList();

            if (!string.IsNullOrWhiteSpace(request.CheckExpression))
                Infrastructure.CheckGrammar.EnsureDeclarable(request.CheckExpression, after);

            if (request.DataType is { } newType && newType != column.DataType)
            {
                var kept = table.Columns
                    .Where(c => c.IsActive && !string.IsNullOrWhiteSpace(c.CheckExpression))
                    .Where(c => c.ColumnId == column.ColumnId
                        ? request.CheckExpression is null
                        : Infrastructure.CheckGrammar.Fields(c.CheckExpression!).Contains(column.LogicalName, StringComparer.OrdinalIgnoreCase));
                // A stored CHECK is read as it stands, by the name it was declared with: a rename in the same request
                // rewrites it only once this gate has passed.
                var stored = after.Append((column.LogicalName, newType)).ToList();
                foreach (var carrier in kept)
                    Infrastructure.CheckGrammar.EnsureTypesFit(carrier.CheckExpression!, stored);
            }
        }

        // Whoever writes a policy reads the table's stored policies under this lock and writes them
        // back; without it, a policy written while the column is renamed could keep the old name. Held
        // until the rename is committed, on a connection of its own.
        await using var policyConnection = renamesLogically ? await _connections.OpenSystemAsync(cancellationToken) : null;
        await using var policyLock = policyConnection is null
            ? null
            : await NativePolicyProjector.LockAsync(policyConnection, table!, cancellationToken);

        // The name, the physical change, the description, the version and the log entry are one change: a
        // column whose update cannot be written down is as it was.
        PostgresException? ddlFailure = null;
        try
        {
            await InUnitAsync(async (connection, transaction) =>
            {
                // Update simple metadata (logical name, default value). The physical column keeps its name
                // here, so a new logical name is a change to metadata alone — and to every policy and CHECK
                // that names the column. A CHECK the request gives the column replaces its own, so that one
                // is not rewritten.
                if (renamesLogically)
                {
                    await RenameColumnWithReadersAsync(
                        connection, transaction, table!, column, request.LogicalName!, request.DefaultValue,
                        ownCheckReplaced: request.CheckExpression is not null, cancellationToken);
                }
                else
                {
                    await _repository.UpdateColumnAsync(request.ColumnId, request.LogicalName, request.DefaultValue, transaction, cancellationToken);
                }

                // Apply DDL changes for type/constraint modifications
                if (hasDdlChanges)
                {
                    try
                    {
                        await ApplyColumnDdlChangesAsync(connection, transaction, table!, column, request, cancellationToken);
                    }
                    catch (PostgresException ex) when (ex.SqlState is not (PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure))
                    {
                        ddlFailure = ex;
                        throw;
                    }

                    // Update metadata for type/constraint changes
                    string? newDataType = request.DataType?.ToString();
                    string? newNativeType = request.DataType.HasValue
                        ? TypeMapper.ToNativeType(request.DataType.Value) : null;

                    await _repository.UpdateColumnMetadataAsync(
                        request.ColumnId, newDataType, newNativeType,
                        request.IsNullable, request.IsUnique,
                        request.CheckExpression, transaction, cancellationToken);
                }

                await _repository.IncrementVersionAsync(column.TableId, transaction, cancellationToken);

                // Log change
                await _changeLogger.LogChangeAsync(new SchemaChangeEntry
                {
                    TableId = column.TableId,
                    Operation = SchemaOperation.UpdateColumn,
                    SchemaVersion = currentVersion + 1,
                    Changes = new
                    {
                        ColumnId = request.ColumnId,
                        OldLogicalName = column.LogicalName,
                        NewLogicalName = request.LogicalName ?? column.LogicalName,
                        OldDataType = column.DataType.ToString(),
                        NewDataType = request.DataType?.ToString(),
                        OldIsNullable = column.IsNullable,
                        NewIsNullable = request.IsNullable,
                        OldIsUnique = column.IsUnique,
                        NewIsUnique = request.IsUnique,
                        NewCheckExpression = request.CheckExpression
                    }
                }, transaction, cancellationToken);
            }, cancellationToken);
        }
        catch (PostgresException ex) when (ReferenceEquals(ex, ddlFailure))
        {
            // The change has been rolled back, so the policies can be read again — on a connection of their own.
            // PostgreSQL will not change the type of a column a policy or a view reads: each was
            // checked against the type it had. Which policy or view that is, is the caller's to know.
            if (ex.SqlState == PostgresErrorCodes.FeatureNotSupported)
            {
                await using var connection = await _connections.OpenSystemAsync(cancellationToken);
                if ((await RowLevelSecurityRefusal.ForColumnAsync(connection, table!, column, "given another type", cancellationToken)
                    ?? await ViewColumnReferences.RefusalAsync(connection, table!, column, "given another type", cancellationToken)) is { } refusal)
                {
                    throw refusal;
                }
            }

            if (ex.SqlState == PostgresErrorCodes.NotNullViolation)
            {
                throw new SchemaException("COLUMN_HAS_EMPTY_VALUES",
                    $"Column '{column.LogicalName}' cannot be made required: some rows have no value in it. Give them one, then require the column.", ex);
            }

            throw new SchemaException("DDL_EXECUTION_FAILED",
                $"Column modification DDL failed: {ex.MessageText}", ex);
        }

        if (renamesLogically)
        {
            _metadataCache?.Invalidate(table!.ProjectId);
        }

        return (await _repository.GetColumnByIdAsync(request.ColumnId, cancellationToken))!;
    }

    /// <summary>
    /// Applies physical DDL changes for column type/constraint modifications, on the transaction of the
    /// change they belong to. What PostgreSQL refuses is the caller's to translate once that change has
    /// been rolled back.
    /// </summary>
    private static async Task ApplyColumnDdlChangesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata table,
        ColumnMetadata column,
        UpdateColumnRequest request,
        CancellationToken cancellationToken)
    {
        // Type change: ALTER COLUMN TYPE
        if (request.DataType.HasValue && request.DataType.Value != column.DataType)
        {
            var newNativeType = TypeMapper.ToNativeType(request.DataType.Value);
            if (!TypeMapper.IsTypeCastSafe(column.DataType, request.DataType.Value) && !request.ForceCast)
            {
                throw new SchemaException("UNSAFE_TYPE_CAST",
                    $"Cannot safely convert column '{column.LogicalName}' from {column.DataType} to {request.DataType.Value}. " +
                    "Data loss may occur. Set ForceCast=true to attempt the conversion, or create a new column and migrate data manually.");
            }

            var alterTypeSql = DdlBuilder.BuildAlterColumnType(
                table.PhysicalName, column.PhysicalName, newNativeType);
            await connection.ExecuteAsync(new CommandDefinition(
                alterTypeSql, transaction: transaction, cancellationToken: cancellationToken));
        }

        // Nullability: the column's own constraint, so a write PostgreSQL takes matches what the metadata
        // says. Requiring a column that some row leaves empty is refused by PostgreSQL, and the whole change
        // with it.
        if (request.IsNullable is { } nullable && nullable != column.IsNullable)
        {
            var nullabilitySql = nullable
                ? DdlBuilder.BuildDropNotNull(table.PhysicalName, column.PhysicalName)
                : DdlBuilder.BuildSetNotNull(table.PhysicalName, column.PhysicalName);
            await connection.ExecuteAsync(new CommandDefinition(
                nullabilitySql, transaction: transaction, cancellationToken: cancellationToken));
        }

        // Unique constraint change
        if (request.IsUnique.HasValue && request.IsUnique.Value != column.IsUnique)
        {
            var constraintName = $"uq_{table.PhysicalName}_{column.PhysicalName}";
            if (request.IsUnique.Value)
            {
                var addUniqueSql = DdlBuilder.BuildAddUniqueConstraint(
                    table.PhysicalName, constraintName, column.PhysicalName,
                    overActiveRowsOnly: table.SoftDeleteEnabled);
                await connection.ExecuteAsync(new CommandDefinition(
                    addUniqueSql, transaction: transaction, cancellationToken: cancellationToken));
            }
            else
            {
                await RelationColumnReferences.DropUniqueAsync(connection, transaction, table, column, cancellationToken);
            }
        }
    }

    public async Task<ColumnMetadata> RenameColumnAsync(
        RenameColumnRequest request,
        CancellationToken cancellationToken = default)
    {
        LogicalNameValidator.ValidateColumnName(request.NewLogicalName);

        var column = await _repository.GetColumnByIdAsync(request.ColumnId, cancellationToken)
            ?? throw new ColumnNotFoundException("unknown", request.ColumnId.ToString());

        var table = await _repository.GetTableByIdAsync(column.TableId, includeColumns: true, cancellationToken)
            ?? throw new TableNotFoundException(column.TableId.ToString());

        // Check for duplicate column name
        if (table.Columns.Any(c => c.ColumnId != request.ColumnId &&
            c.LogicalName.Equals(request.NewLogicalName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new DuplicateNameException("Column", request.NewLogicalName);
        }

        // Acquire advisory lock. The version is checked under it: of two requests that saw the same version
        // the one that gets the lock second finds it moved, and is refused rather than applied on top.
        await using var lockHandle = await _lockManager.AcquireDdlLockAsync(
            $"table:{column.TableId}",
            _options.LockTimeout,
            cancellationToken);

        // Optimistic concurrency check
        var currentVersion = await _repository.GetCurrentVersionAsync(column.TableId, cancellationToken: cancellationToken);
        if (currentVersion != request.ExpectedVersion)
        {
            throw new SchemaVersionConflictException(request.ExpectedVersion, currentVersion);
        }

        // Whoever writes a policy reads the table's stored policies under this lock and writes them
        // back; without it, a policy written while the column is renamed could keep the old name. Held
        // until the rename is committed, on a connection of its own.
        await using var policyConnection = await _connections.OpenSystemAsync(cancellationToken);
        await using var policyLock = await NativePolicyProjector.LockAsync(policyConnection, table, cancellationToken);

        // The rename, the version and the log entry are one change.
        await InUnitAsync(async (connection, transaction) =>
        {
            await RenameColumnWithReadersAsync(
                connection, transaction, table, column, request.NewLogicalName, defaultValue: null, ownCheckReplaced: false, cancellationToken);

            await _repository.IncrementVersionAsync(column.TableId, transaction, cancellationToken);

            // Log change
            await _changeLogger.LogChangeAsync(new SchemaChangeEntry
            {
                TableId = column.TableId,
                Operation = SchemaOperation.RenameColumn,
                SchemaVersion = currentVersion + 1,
                Changes = new
                {
                    ColumnId = request.ColumnId,
                    OldLogicalName = column.LogicalName,
                    NewLogicalName = request.NewLogicalName
                }
            }, transaction, cancellationToken);
        }, cancellationToken);

        // Written on a connection of its own, not through the repository: the cached definitions are
        // emptied here, once the rename is committed.
        _metadataCache?.Invalidate(table.ProjectId);

        return (await _repository.GetColumnByIdAsync(request.ColumnId, cancellationToken))!;
    }

    /// <summary>
    /// Gives a column its new logical name — the physical one is given once, and the constraints named after it
    /// are found by it — and follows the change in every row-level security
    /// policy, every CHECK, every formula, every webhook filter and every index of the table that reads the column, and
    /// in every view, lookup and rollup that does (<see cref="ViewColumnReferences"/>, <see cref="DerivedColumnReferences"/>,
    /// <see cref="IndexColumnReferences"/>), on the transaction given. All are written in logical column names: a rename that left a policy behind would
    /// leave one nothing can translate any more, one that left a CHECK behind would leave a constraint reading
    /// a field no row has, which the evaluator skips, one that left a formula behind would leave every read of
    /// the table refused (<see cref="FormulaColumns"/>), and one that left a filter behind would leave a webhook
    /// no row matches (<see cref="WebhookFilterColumns"/>). The caller holds the table's DDL lock and its policy lock
    /// (<see cref="NativePolicyProjector.LockAsync"/>) until it has committed. With <c>ownCheckReplaced</c> the change
    /// gives the column a CHECK of its own, so the one it has is not rewritten.
    /// </summary>
    /// <exception cref="SchemaException">
    /// <c>COLUMN_USED_BY_CHECK</c>: a CHECK reads the column and cannot read the new name as a field.
    /// <c>COLUMN_USED_BY_WEBHOOK</c>: a webhook filter names the column and already names the new name.
    /// <c>COLUMN_USED_BY_FORMULA</c>: a formula names the column and cannot be written to name the new name.
    /// <c>COLUMN_USED_BY_VIEW</c>: a view names the column and cannot name the new name, or uses it for something else.
    /// <c>COLUMN_USED_BY_LOOKUP</c>, <c>COLUMN_USED_BY_ROLLUP</c>: one orders by the column and cannot by the new name.
    /// </exception>
    private static async Task RenameColumnWithReadersAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata table,
        ColumnMetadata column,
        string newLogicalName,
        string? defaultValue,
        bool ownCheckReplaced,
        CancellationToken cancellationToken)
    {
        var checks = await RenameColumnInChecksAsync(
            connection, transaction, table, column, newLogicalName, ownCheckReplaced, cancellationToken);
        var filters = await WebhookFilterColumns.PlanRenameAsync(
            connection, transaction, table, column.LogicalName, newLogicalName, cancellationToken);
        var formulas = await FormulaColumns.PlanRenameAsync(
            connection, transaction, table, column.LogicalName, newLogicalName, cancellationToken);
        var views = await ViewColumnReferences.PlanRenameAsync(
            connection, transaction, table, column.LogicalName, newLogicalName, cancellationToken);
        var derived = await DerivedColumnReferences.PlanRenameAsync(
            connection, transaction, table, column.LogicalName, newLogicalName, cancellationToken);

        await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE morphdb._morph_columns
            SET logical_name = @LogicalName,
                default_value = COALESCE(@DefaultValue, default_value)
            WHERE column_id = @ColumnId
            """,
            new { column.ColumnId, LogicalName = newLogicalName, DefaultValue = defaultValue },
            transaction,
            cancellationToken: cancellationToken));

        await NativePolicyProjector.RenameColumnInStoredAsync(
            connection, transaction, table, column.LogicalName, newLogicalName, cancellationToken);

        foreach (var (columnId, expression) in checks)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE morphdb._morph_columns SET check_expr = @Expression WHERE column_id = @ColumnId",
                new { ColumnId = columnId, Expression = expression },
                transaction,
                cancellationToken: cancellationToken));
        }

        await WebhookFilterColumns.WriteAsync(connection, transaction, filters, cancellationToken);
        await FormulaColumns.WriteAsync(connection, transaction, formulas, cancellationToken);
        await ViewColumnReferences.WriteAsync(connection, transaction, views, cancellationToken);
        await DerivedColumnReferences.WriteAsync(connection, transaction, derived, cancellationToken);
        await IndexColumnReferences.RenameAsync(
            connection, transaction, table, column, newLogicalName, cancellationToken);
    }

    /// <summary>
    /// Every CHECK of the table that reads <paramref name="column"/>, rewritten to read it as <paramref name="newLogicalName"/>
    /// (<see cref="Infrastructure.CheckGrammar.TryRenameField"/>) — the column that carries it and its new text. Read on the
    /// transaction of the rename, before anything is written, so a refusal changes nothing.
    /// </summary>
    private static async Task<List<(Guid ColumnId, string Expression)>> RenameColumnInChecksAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata table,
        ColumnMetadata column,
        string newLogicalName,
        bool ownCheckReplaced,
        CancellationToken cancellationToken)
    {
        var carriers = await ReadChecksAsync(connection, transaction, table, cancellationToken);

        var rewritten = new List<(Guid ColumnId, string Expression)>();
        foreach (var carrier in carriers)
        {
            if (ownCheckReplaced && carrier.ColumnId == column.ColumnId)
                continue;

            if (!Infrastructure.CheckGrammar.TryRenameField(carrier.Expression, column.LogicalName, newLogicalName, out var expression))
            {
                throw new SchemaException(
                    "COLUMN_USED_BY_CHECK",
                    $"Column '{column.LogicalName}' of table '{table.LogicalName}' cannot be renamed to '{newLogicalName}': "
                    + $"the CHECK '{carrier.Expression}' of column '{carrier.LogicalName}' reads it, and cannot read '{newLogicalName}' as a field. "
                    + "Give it a name a CHECK reads as a field (letters, digits and underscores, not a literal or a keyword), or change the CHECK first.");
            }

            if (expression != carrier.Expression)
                rewritten.Add((carrier.ColumnId, expression));
        }

        return rewritten;
    }

    /// <summary>
    /// Every CHECK of the table's columns, each with the column that carries it, read on the transaction given. Read after
    /// the table's DDL lock is taken, so no CHECK can change before the caller has committed.
    /// </summary>
    private static async Task<IEnumerable<(Guid ColumnId, string LogicalName, string Expression)>> ReadChecksAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata table,
        CancellationToken cancellationToken) =>
        await connection.QueryAsync<(Guid ColumnId, string LogicalName, string Expression)>(new CommandDefinition(
            """
            SELECT column_id, logical_name, check_expr
            FROM morphdb._morph_columns
            WHERE table_id = @TableId AND is_active = true AND btrim(coalesce(check_expr, '')) <> ''
            """,
            new { table.TableId },
            transaction,
            cancellationToken: cancellationToken));

    /// <summary>
    /// Refuses to delete <paramref name="column"/> while a CHECK of another column reads it: the evaluator skips a
    /// comparison whose field has no value, so that CHECK would be left constraining nothing. The column's own CHECK goes
    /// with it.
    /// </summary>
    /// <exception cref="SchemaException"><c>COLUMN_USED_BY_CHECK</c>, naming each CHECK and the column that carries it.</exception>
    private static async Task EnsureNoCheckReadsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata table,
        ColumnMetadata column,
        CancellationToken cancellationToken)
    {
        var readers = (await ReadChecksAsync(connection, transaction, table, cancellationToken))
            .Where(c => c.ColumnId != column.ColumnId
                && Infrastructure.CheckGrammar.Fields(c.Expression).Contains(column.LogicalName, StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (readers.Count == 0)
            return;

        throw new SchemaException(
            "COLUMN_USED_BY_CHECK",
            $"Column '{column.LogicalName}' of table '{table.LogicalName}' cannot be deleted: "
            + string.Join("; ", readers.Select(r => $"the CHECK '{r.Expression}' of column '{r.LogicalName}' reads it"))
            + (readers.Count == 1 ? ". Change or clear that CHECK first." : ". Change or clear those CHECKs first."));
    }

    public async Task DeleteColumnAsync(
        Guid columnId,
        CancellationToken cancellationToken = default)
    {
        var column = await _repository.GetColumnByIdAsync(columnId, cancellationToken)
            ?? throw new ColumnNotFoundException("unknown", columnId.ToString());

        var table = await _repository.GetTableByIdAsync(column.TableId, cancellationToken: cancellationToken)
            ?? throw new TableNotFoundException(column.TableId.ToString());

        // Acquire advisory lock
        await using var lockHandle = await _lockManager.AcquireDdlLockAsync(
            $"table:{column.TableId}",
            _options.LockTimeout,
            cancellationToken);

        var currentVersion = await _repository.GetCurrentVersionAsync(column.TableId, cancellationToken: cancellationToken);

        try
        {
            // The physical column, its description, the version and the log entry are one change: a column
            // whose deletion cannot be written down is still there.
            await InUnitAsync(async (connection, transaction) =>
            {
                await EnsureNoCheckReadsAsync(connection, transaction, table, column, cancellationToken);
                await WebhookFilterColumns.EnsureNoneNamesAsync(connection, transaction, table, column.LogicalName, cancellationToken);
                await FormulaColumns.EnsureNoneNamesAsync(connection, transaction, table, column, cancellationToken);
                await DerivedColumnReferences.EnsureNoneNeedsAsync(connection, transaction, table, column, cancellationToken);
                await RelationColumnReferences.EnsureNonePointsAtAsync(connection, transaction, table, column, cancellationToken);

                var dropColumnSql = DdlBuilder.BuildDropColumn(table.PhysicalName, column.PhysicalName);
                await connection.ExecuteAsync(new CommandDefinition(dropColumnSql, transaction: transaction, cancellationToken: cancellationToken));
                var droppedIndexes = await IndexColumnReferences.ForgetDroppedAsync(connection, transaction, table, cancellationToken);
                var droppedRelations = await RelationColumnReferences.DeleteDeclaredOnAsync(connection, transaction, column, cancellationToken);

                // Soft delete metadata
                await _repository.SoftDeleteColumnAsync(columnId, transaction, cancellationToken);
                await _repository.IncrementVersionAsync(column.TableId, transaction, cancellationToken);

                // Log change
                await _changeLogger.LogChangeAsync(new SchemaChangeEntry
                {
                    TableId = column.TableId,
                    Operation = SchemaOperation.DeleteColumn,
                    SchemaVersion = currentVersion + 1,
                    Changes = new
                    {
                        ColumnId = columnId,
                        column.LogicalName,
                        DroppedIndexes = droppedIndexes,
                        DroppedRelations = droppedRelations
                    }
                }, transaction, cancellationToken);
            }, cancellationToken);
        }
        catch (PostgresException pg) when (pg.SqlState == PostgresErrorCodes.DependentObjectsStillExist)
        {
            // A policy that reads the column depends on it, and the DROP carries no CASCADE —
            // deliberately: removing a column must not quietly remove the rule that guarded the
            // table's rows. A view that reads it depends on it the same way. The caller changes or
            // deletes the policy or the view first, and is told which.
            // (The failed change has been rolled back; they are read on a connection of their own.)
            await using var connection = await _connections.OpenSystemAsync(cancellationToken);
            if ((await RowLevelSecurityRefusal.ForColumnAsync(connection, table, column, "deleted", cancellationToken)
                ?? await ViewColumnReferences.RefusalAsync(connection, table, column, "deleted", cancellationToken)) is { } refusal)
            {
                throw refusal;
            }

            throw;
        }
    }

    #endregion

    #region Index Operations

    public async Task<IndexMetadata> CreateIndexAsync(
        CreateIndexRequest request,
        CancellationToken cancellationToken = default)
    {
        LogicalNameValidator.ValidateEntityName(request.LogicalName, "Index");

        var table = await _repository.GetTableByIdAsync(request.TableId, includeColumns: true, cancellationToken)
            ?? throw new TableNotFoundException(request.TableId.ToString());

        var indexColumns = ResolveIndexColumns(request, table);

        // Acquire advisory lock
        await using var lockHandle = await _lockManager.AcquireDdlLockAsync(
            $"table:{request.TableId}",
            _options.LockTimeout,
            cancellationToken);

        // The index's physical name follows its logical one, so a name that is taken would only be met as
        // PostgreSQL's own refusal. Checked under the lock, it also catches a request still in flight.
        if ((await _repository.GetIndexesByTableIdAsync(request.TableId, cancellationToken)).Any(i => i.LogicalName == request.LogicalName))
        {
            throw new DuplicateNameException("Index", request.LogicalName);
        }

        return await InUnitAsync(
            (connection, transaction) => CreateIndexInAsync(request, table, indexColumns, connection, transaction, cancellationToken),
            cancellationToken);
    }

    /// <summary>The columns an index is declared over, each of them a column of <paramref name="table"/>.</summary>
    private static List<IndexColumnInfo> ResolveIndexColumns(CreateIndexRequest request, TableMetadata table)
    {
        var indexColumns = new List<IndexColumnInfo>();
        foreach (var colId in request.ColumnIds)
        {
            var column = table.Columns.FirstOrDefault(c => c.ColumnId == colId)
                ?? throw new ColumnNotFoundException(table.LogicalName, colId.ToString());

            indexColumns.Add(new IndexColumnInfo
            {
                ColumnId = colId,
                LogicalName = column.LogicalName,
                PhysicalName = column.PhysicalName
            });
        }

        return indexColumns;
    }

    /// <summary>
    /// Builds an index and writes its description, on the transaction given. The table is passed in rather
    /// than read: it may be one the same transaction created, which nobody else can see yet.
    /// </summary>
    private async Task<IndexMetadata> CreateIndexInAsync(
        CreateIndexRequest request,
        TableMetadata table,
        IReadOnlyList<IndexColumnInfo> indexColumns,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var indexId = Guid.NewGuid();
        var physicalIndexName = _nameHasher.GenerateIndexName(request.TableId, request.LogicalName);

        var index = new IndexMetadata
        {
            IndexId = indexId,
            TableId = request.TableId,
            LogicalName = request.LogicalName,
            PhysicalName = physicalIndexName,
            Columns = indexColumns,
            IndexType = request.IndexType,
            IsUnique = request.IsUnique,
            WhereClause = request.WhereClause,
            IsActive = true
        };

        // Execute DDL
        var createIndexSql = DdlBuilder.BuildCreateIndex(new IndexDefinition
        {
            PhysicalName = physicalIndexName,
            TablePhysicalName = table.PhysicalName,
            Columns = indexColumns,
            IndexType = request.IndexType,
            IsUnique = request.IsUnique,
            WhereClause = TranslateIndexPredicate(request.WhereClause, table)
        });
        await DefinitionRefusal.AsInvalidExpressionAsync(
            "The index definition",
            "a predicate may use only the table's own columns, written as the table's own reads name them -- unquoted -- "
            + "and only functions PostgreSQL marks immutable.",
            () => connection.ExecuteAsync(new CommandDefinition(createIndexSql, transaction: transaction, cancellationToken: cancellationToken)));

        // Insert metadata and increment version
        var insertedIndex = await _repository.InsertIndexAsync(index, transaction, cancellationToken);
        await _repository.IncrementVersionAsync(request.TableId, transaction, cancellationToken);

        var newVersion = await _repository.GetCurrentVersionAsync(request.TableId, transaction, cancellationToken);

        // Log change
        await _changeLogger.LogChangeAsync(new SchemaChangeEntry
        {
            TableId = request.TableId,
            Operation = SchemaOperation.CreateIndex,
            SchemaVersion = newVersion,
            Changes = new
            {
                index.LogicalName,
                index.PhysicalName,
                ColumnCount = request.ColumnIds.Count
            }
        }, transaction, cancellationToken);

        return insertedIndex;
    }

    /// <summary>
    /// An index predicate is written in the table's own column names, like a view expression or a policy;
    /// the DDL needs the names the table is stored under. A name that is no column of the table is left as
    /// written (it may be a keyword or a function), and PostgreSQL then refuses the definition.
    /// </summary>
    private static string? TranslateIndexPredicate(string? predicate, TableMetadata table)
    {
        if (string.IsNullOrWhiteSpace(predicate))
        {
            return predicate;
        }

        // Before the names are replaced: a refusal quotes the predicate, and must quote it as it was written.
        InlineExpressionValidator.Validate(predicate, "Index predicate");

        return SqlIdentifierRewriter.Rewrite(predicate, token =>
            table.Columns.FirstOrDefault(c => c.LogicalName == token) is { } column
                ? DdlBuilder.QuoteIdentifier(column.PhysicalName)
                : token.StartsWith('_') ? DdlBuilder.QuoteIdentifier(token) : null);
    }

    public async Task DeleteIndexAsync(
        Guid indexId,
        CancellationToken cancellationToken = default)
    {
        var index = await _repository.GetIndexByIdAsync(indexId, cancellationToken)
            ?? throw new SchemaException("INDEX_NOT_FOUND", $"Index with ID '{indexId}' not found.");

        // Acquire advisory lock
        await using var lockHandle = await _lockManager.AcquireDdlLockAsync(
            $"table:{index.TableId}",
            _options.LockTimeout,
            cancellationToken);

        var currentVersion = await _repository.GetCurrentVersionAsync(index.TableId, cancellationToken: cancellationToken);

        // The physical index, its description, the version and the log entry are one change.
        await InUnitAsync(async (connection, transaction) =>
        {
            var dropIndexSql = DdlBuilder.BuildDropIndex(index.PhysicalName);
            await connection.ExecuteAsync(new CommandDefinition(dropIndexSql, transaction: transaction, cancellationToken: cancellationToken));

            // Soft delete metadata
            await _repository.SoftDeleteIndexAsync(indexId, transaction, cancellationToken);
            await _repository.IncrementVersionAsync(index.TableId, transaction, cancellationToken);

            // Log change
            await _changeLogger.LogChangeAsync(new SchemaChangeEntry
            {
                TableId = index.TableId,
                Operation = SchemaOperation.DeleteIndex,
                SchemaVersion = currentVersion + 1,
                Changes = new
                {
                    index.LogicalName,
                    index.PhysicalName
                }
            }, transaction, cancellationToken);
        }, cancellationToken);
    }

    #endregion

    #region Relation Operations

    public async Task<RelationMetadata> CreateRelationAsync(
        CreateRelationRequest request,
        CancellationToken cancellationToken = default)
    {
        LogicalNameValidator.ValidateEntityName(request.LogicalName, "Relation");

        // Validate source table and column
        var sourceTable = await _repository.GetTableByIdAsync(request.SourceTableId, includeColumns: true, cancellationToken)
            ?? throw new TableNotFoundException(request.SourceTableId.ToString());

        var sourceColumn = sourceTable.Columns.FirstOrDefault(c => c.ColumnId == request.SourceColumnId)
            ?? throw new ColumnNotFoundException(sourceTable.LogicalName, request.SourceColumnId.ToString());

        // Validate target table and column
        var targetTable = await _repository.GetTableByIdAsync(request.TargetTableId, includeColumns: true, cancellationToken)
            ?? throw new TableNotFoundException(request.TargetTableId.ToString());

        var targetColumn = targetTable.Columns.FirstOrDefault(c => c.ColumnId == request.TargetColumnId)
            ?? throw new ColumnNotFoundException(targetTable.LogicalName, request.TargetColumnId.ToString());

        // A request that does not state enforcement takes the project's standing answer. This is
        // resolved once, here, and stored on the relation: the physical constraint below is decided
        // from the same value, and a project that changes its default later must not leave existing
        // relations claiming an enforcement the database no longer backs.
        var enforceOnWrite = request.EnforceOnWrite ?? await GetDefaultEnforceOnWriteAsync(
            request.ProjectId, cancellationToken);

        // Lock both tables: two requests may relate the same pair in opposite directions.
        await using var locks = await TableDdlLocks.AcquireAsync(
            _lockManager, [request.SourceTableId, request.TargetTableId], _options.LockTimeout, cancellationToken);

        // The foreign key's name follows its table and column, so a column carries one: a second enforced
        // relation on it would meet PostgreSQL's refusal of the name. Said here, under the locks, in the
        // caller's own words.
        if (request.RelationType != RelationType.ManyToMany && _options.CreatePhysicalForeignKeys && enforceOnWrite
            && (await _repository.GetRelationsByTableIdAsync(request.SourceTableId, cancellationToken)).Any(r =>
                r.SourceColumnId == request.SourceColumnId && r.RelationType != RelationType.ManyToMany && r.EnforceOnWrite))
        {
            throw new SchemaException(
                "DDL_EXECUTION_FAILED",
                $"Column '{sourceColumn.LogicalName}' of table '{sourceTable.LogicalName}' already has an enforced relation: " +
                "delete it before creating another on the same column.");
        }

        var relationId = Guid.NewGuid();

        // A junction table with its index, the foreign key, the relation's description, the version and the
        // log entry are one change: whatever is built before a failure is taken back with it.
        return await InUnitAsync(async (connection, transaction) =>
        {
            Guid? junctionTableId = null;
            string? junctionTableName = null;

            // For ManyToMany relations, auto-generate junction table
            if (request.RelationType == RelationType.ManyToMany)
            {
                junctionTableName = request.JunctionTableName
                    ?? $"{sourceTable.LogicalName}_{targetTable.LogicalName}";

                var junctionTable = await CreateJunctionTableAsync(
                    request.ProjectId,
                    junctionTableName,
                    sourceTable,
                    targetTable,
                    connection,
                    transaction,
                    cancellationToken);

                junctionTableId = junctionTable.TableId;
            }

            var relation = new RelationMetadata
            {
                RelationId = relationId,
                ProjectId = request.ProjectId,
                LogicalName = request.LogicalName,
                SourceTableId = request.SourceTableId,
                SourceColumnId = request.SourceColumnId,
                TargetTableId = request.TargetTableId,
                TargetColumnId = request.TargetColumnId,
                SourceTableName = sourceTable.LogicalName,
                SourceColumnName = sourceColumn.LogicalName,
                TargetTableName = targetTable.LogicalName,
                TargetColumnName = targetColumn.LogicalName,
                RelationType = request.RelationType,
                OnDelete = request.OnDelete,
                MaxHierarchyDepth = request.MaxHierarchyDepth,
                JunctionTableId = junctionTableId,
                JunctionTableName = junctionTableName,
                // Whether the relation is checked on write is the caller's to say: these were pinned
                // to true here, so the request's values were discarded and every relation enforced
                // regardless.
                EnforceOnWrite = enforceOnWrite,
                VirtualCascade = request.VirtualCascade,
                IsActive = true
            };

            // For non-ManyToMany, create the physical FK. Referential integrity is enforced by the
            // database — app-layer validation runs ahead of it to translate a caller's mistake into a
            // 4xx, not to replace the backstop. The option below exists for deployments that manage
            // constraints out of band, not as the recommended shape.
            //
            // A relation that resolves to non-enforcing gets no physical constraint either. Without
            // this clause EnforceOnWrite would only turn off the layer that answers politely: the
            // database would still reject the write, so the option would appear to do nothing. It reads
            // the resolved value rather than the request, so a project default reaches both layers or
            // neither — the same switch that is otherwise only half thrown.
            if (request.RelationType != RelationType.ManyToMany
                && _options.CreatePhysicalForeignKeys
                && enforceOnWrite)
            {
                var constraintName = $"fk_{sourceTable.PhysicalName}_{sourceColumn.PhysicalName}";
                var addFkSql = DdlBuilder.BuildAddForeignKey(new ForeignKeyDefinition
                {
                    ConstraintName = constraintName,
                    SourceTablePhysicalName = sourceTable.PhysicalName,
                    SourceColumnPhysicalName = sourceColumn.PhysicalName,
                    TargetTablePhysicalName = targetTable.PhysicalName,
                    TargetColumnPhysicalName = targetColumn.PhysicalName,
                    OnDelete = request.OnDelete
                });
                await connection.ExecuteAsync(new CommandDefinition(addFkSql, transaction: transaction, cancellationToken: cancellationToken));
            }

            // Insert metadata and increment version
            var insertedRelation = await _repository.InsertRelationAsync(relation, transaction, cancellationToken);
            await _repository.IncrementVersionAsync(request.SourceTableId, transaction, cancellationToken);

            var newVersion = await _repository.GetCurrentVersionAsync(request.SourceTableId, transaction, cancellationToken);

            // Log change
            await _changeLogger.LogChangeAsync(new SchemaChangeEntry
            {
                TableId = request.SourceTableId,
                Operation = SchemaOperation.CreateRelation,
                SchemaVersion = newVersion,
                Changes = new
                {
                    relation.LogicalName,
                    SourceTable = sourceTable.LogicalName,
                    TargetTable = targetTable.LogicalName,
                    JunctionTable = junctionTableName,
                    IsSelfReferential = relation.IsSelfReferential
                }
            }, transaction, cancellationToken);

            return insertedRelation;
        }, cancellationToken);
    }

    /// <summary>
    /// Creates a junction table for ManyToMany relations.
    /// The junction table contains source_id and target_id columns.
    /// </summary>
    private async Task<TableMetadata> CreateJunctionTableAsync(
        Guid projectId,
        string junctionTableName,
        TableMetadata sourceTable,
        TableMetadata targetTable,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        // Find the _id columns from source and target tables
        var sourceIdColumn = sourceTable.Columns.FirstOrDefault(c => c.LogicalName == "_id")
            ?? throw new InvalidOperationException($"Source table '{sourceTable.LogicalName}' must have _id column for M:N relation");
        var targetIdColumn = targetTable.Columns.FirstOrDefault(c => c.LogicalName == "_id")
            ?? throw new InvalidOperationException($"Target table '{targetTable.LogicalName}' must have _id column for M:N relation");

        // Create junction table columns
        var junctionColumns = new List<CreateColumnRequest>
        {
            new()
            {
                LogicalName = $"{sourceTable.LogicalName}_id",
                DataType = sourceIdColumn.DataType,
                IsNullable = false,
                IsIndexed = true
            },
            new()
            {
                LogicalName = $"{targetTable.LogicalName}_id",
                DataType = targetIdColumn.DataType,
                IsNullable = false,
                IsIndexed = true
            }
        };

        // Create the junction table
        var junctionTableRequest = new CreateTableRequest
        {
            ProjectId = projectId,
            LogicalName = junctionTableName,
            Columns = junctionColumns,
            SystemColumns = new SystemColumnOptions
            {
                VersioningEnabled = true,
                AuditFieldsEnabled = false,
                SoftDeleteEnabled = false
            }
        };

        LogicalNameValidator.ValidateEntityName(junctionTableRequest.LogicalName, "Table");
        await EnsureTableNameFreeAsync(projectId, junctionTableName, cancellationToken);
        var junctionTableId = Guid.NewGuid();
        var junctionPhysicalName = await FreeTableNameAsync(projectId, junctionTableName, junctionTableId, cancellationToken);

        // The junction table is made on the caller's transaction, so nobody can see it -- and nothing is
        // left of it -- unless the relation that needs it is made.
        var junctionTable = await ApplyTableAsync(PlanTable(junctionTableRequest, junctionTableId, junctionPhysicalName), connection, transaction, cancellationToken);

        // Create unique composite index on (source_id, target_id) to prevent duplicates
        var junctionSourceCol = junctionTable.Columns.First(c => c.LogicalName == $"{sourceTable.LogicalName}_id");
        var junctionTargetCol = junctionTable.Columns.First(c => c.LogicalName == $"{targetTable.LogicalName}_id");

        var pairIndex = new CreateIndexRequest
        {
            TableId = junctionTable.TableId,
            LogicalName = $"ux_{junctionTableName}_pair",
            ColumnIds = [junctionSourceCol.ColumnId, junctionTargetCol.ColumnId],
            IsUnique = true,
            IndexType = IndexType.BTree
        };
        await CreateIndexInAsync(pairIndex, junctionTable, ResolveIndexColumns(pairIndex, junctionTable), connection, transaction, cancellationToken);

        return junctionTable;
    }

    /// <summary>
    /// The project's standing answer for relations that do not declare their own enforcement.
    /// A project row that does not exist, or has no settings, enforces — the constitution's default
    /// applies to a project that never said anything, not just to one that said "enforce".
    /// </summary>
    private async Task<bool> GetDefaultEnforceOnWriteAsync(
        Guid projectId,
        CancellationToken cancellationToken)
    {
        var project = await _projectRepository.GetByIdAsync(projectId, cancellationToken);
        return project?.Settings?.DefaultEnforceOnWrite ?? true;
    }

    public async Task DeleteRelationAsync(
        Guid relationId,
        CancellationToken cancellationToken = default)
    {
        var relation = await _repository.GetRelationByIdAsync(relationId, cancellationToken)
            ?? throw new SchemaException("RELATION_NOT_FOUND", $"Relation with ID '{relationId}' not found.");

        var sourceTable = await _repository.GetTableByIdAsync(relation.SourceTableId, includeColumns: true, cancellationToken)
            ?? throw new TableNotFoundException(relation.SourceTableId.ToString());

        // None when an earlier version deleted the column and left the relation: the foreign key went with the column.
        var sourceColumn = sourceTable.Columns.FirstOrDefault(c => c.ColumnId == relation.SourceColumnId);

        // Acquire advisory lock
        await using var lockHandle = await _lockManager.AcquireDdlLockAsync(
            $"table:{relation.SourceTableId}",
            _options.LockTimeout,
            cancellationToken);

        var currentVersion = await _repository.GetCurrentVersionAsync(relation.SourceTableId, cancellationToken: cancellationToken);

        // A many-to-many relation made a junction table of its own, and it goes with the relation: its rows are the links
        // the relation holds, and nothing reads them once the relation is gone. A relation stored before the table was
        // recorded names none and leaves it, as it always did.
        var junction = relation.RelationType == RelationType.ManyToMany && relation.JunctionTableId is { } junctionId
            ? await _repository.GetTableByIdAsync(junctionId, cancellationToken: cancellationToken)
            : null;

        // The foreign key (or the junction table), the relation's description, the version and the log entry are one change.
        await InUnitAsync(async (connection, transaction) =>
        {
            if (junction is not null)
            {
                await connection.ExecuteAsync(new CommandDefinition(DdlBuilder.BuildDropTable(junction.PhysicalName), transaction: transaction, cancellationToken: cancellationToken));
                await _repository.SoftDeleteTableAsync(junction.TableId, transaction, cancellationToken);
                await _changeLogger.LogChangeAsync(new SchemaChangeEntry
                {
                    TableId = junction.TableId,
                    Operation = SchemaOperation.DeleteTable,
                    SchemaVersion = junction.SchemaVersion,
                    Changes = new { junction.LogicalName }
                }, transaction, cancellationToken);
            }
            else if (sourceColumn is not null)
            {
                await RelationColumnReferences.DropForeignKeysAsync(connection, transaction, sourceTable, sourceColumn, relation, cancellationToken);
            }

            // Soft delete metadata
            await _repository.SoftDeleteRelationAsync(relationId, transaction, cancellationToken);
            await _repository.IncrementVersionAsync(relation.SourceTableId, transaction, cancellationToken);

            // Log change
            await _changeLogger.LogChangeAsync(new SchemaChangeEntry
            {
                TableId = relation.SourceTableId,
                Operation = SchemaOperation.DeleteRelation,
                SchemaVersion = currentVersion + 1,
                Changes = new
                {
                    relation.LogicalName,
                    RelationId = relationId
                }
            }, transaction, cancellationToken);
        }, cancellationToken);
    }

    #endregion

    #region Private Helpers

    private static ColumnMetadata CreateSystemColumn(
        Guid tableId,
        string logicalName,
        MorphDataType dataType,
        int ordinalPosition,
        bool isPrimaryKey = false,
        bool isNullable = false)
    {
        var columnId = Guid.NewGuid();
        // System columns are NOT hashed - physical name equals logical name
        var physicalName = logicalName;
        var nativeType = TypeMapper.ToNativeType(dataType);

        return new ColumnMetadata
        {
            ColumnId = columnId,
            TableId = tableId,
            LogicalName = logicalName,
            PhysicalName = physicalName,
            DataType = dataType,
            NativeType = nativeType,
            IsNullable = isNullable,
            IsPrimaryKey = isPrimaryKey,
            IsSystemColumn = true,
            OrdinalPosition = ordinalPosition,
            IsActive = true
        };
    }

    #endregion

    private static JsonDocument BuildDescriptor(SystemColumnOptions sysOpts, IReadOnlyDictionary<string, string>? metadata)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            metadata = metadata is { Count: > 0 } ? metadata : null,
            systemColumns = new
            {
                timestamps = true,
                versioning = sysOpts.VersioningEnabled,
                auditFields = sysOpts.AuditFieldsEnabled,
                softDelete = sysOpts.SoftDeleteEnabled,
                ownership = sysOpts.OwnershipEnabled,
                hierarchy = sysOpts.HierarchyEnabled,
                sourceTracking = sysOpts.SourceTrackingEnabled,
                rowState = sysOpts.RowStateEnabled
            }
        });
        return JsonDocument.Parse(json);
    }
}

/// <summary>
/// Options for PostgresSchemaManager.
/// </summary>
public sealed class SchemaManagerOptions
{
    /// <summary>
    /// Timeout for acquiring advisory locks.
    /// </summary>
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// When true (the default, and the supported shape), referential integrity is enforced by
    /// physical FK constraints, with app-layer validation ahead of them for clean error reporting.
    /// Setting this to false leaves only the app-layer check, which cannot hold under concurrency.
    /// Reachable only when embedding the library — configured through the AddMorphDbNpgsql
    /// callback; the server does not bind it from configuration, so a hosted instance always
    /// creates them.
    /// </summary>
    public bool CreatePhysicalForeignKeys { get; init; } = true;
}
