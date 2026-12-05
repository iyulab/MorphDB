using System.Text.Json;
using Dapper;
using MorphDB.Core.Models;
using MorphDB.Npgsql.Infrastructure;
using Npgsql;

namespace MorphDB.Npgsql.Repositories;

/// <summary>
/// Dapper-based implementation of metadata repository.
/// </summary>
public sealed class MetadataRepository : IMetadataRepository
{
    private readonly MorphConnectionFactory _connections;
    private readonly MetadataCache _cache;

    /// <summary>A repository with no cache of its own — every definition is read from the database.</summary>
    public MetadataRepository(MorphConnectionFactory connections)
        : this(connections, new MetadataCache())
    {
    }

    /// <param name="connections">Where connections come from.</param>
    /// <param name="cache">
    /// Definitions kept in memory, served while it is started (<see cref="MetadataCache.Start"/>). This
    /// repository empties it after every write it makes.
    /// </param>
    public MetadataRepository(MorphConnectionFactory connections, MetadataCache cache)
    {
        _connections = connections;
        _cache = cache;
    }

    /// <summary>
    /// The connection a write runs on: the transaction's own when it is given, so the write is one of the
    /// statements that commit or roll back together; otherwise a connection opened for this one write.
    /// </summary>
    private async ValueTask<ScopedConnection> LeaseSystemAsync(NpgsqlTransaction? transaction, CancellationToken cancellationToken) =>
        transaction is null
            ? new ScopedConnection(await _connections.OpenSystemAsync(cancellationToken).ConfigureAwait(false), null, ownsConnection: true)
            : new ScopedConnection(
                transaction.Connection ?? throw new InvalidOperationException("The transaction has already ended."),
                transaction,
                ownsConnection: false);

    /// <summary>
    /// A write made inside a transaction is seen by nobody else until it commits, so it does not empty the
    /// cache yet: a read in between would fill it again with what is still the old definition. Whoever
    /// commits calls <see cref="InvalidateCache"/>.
    /// </summary>
    private void InvalidateUnlessIn(NpgsqlTransaction? transaction)
    {
        if (transaction is null)
            _cache.Invalidate();
    }

    /// <inheritdoc />
    public void InvalidateCache() => _cache.Invalidate();

    #region Table Operations

    public async Task<TableMetadata> InsertTableAsync(
        TableMetadata table,
        NpgsqlTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            INSERT INTO morphdb._morph_tables
                (table_id, project_id, logical_name, physical_name, schema_version, descriptor)
            VALUES
                (@TableId, @ProjectId, @LogicalName, @PhysicalName, @SchemaVersion, @Descriptor::jsonb)
            RETURNING table_id, project_id, logical_name, physical_name, schema_version,
                      descriptor, is_active, created_at, updated_at
            """;

        await using var lease = await LeaseSystemAsync(transaction, cancellationToken);
        var connection = lease.Connection;
        var result = await MetadataConstraintTranslation.AsDuplicateNameAsync(
            "Table",
            table.LogicalName,
            () => connection.QuerySingleAsync<TableRow>(sql, new
            {
                table.TableId,
                table.ProjectId,
                table.LogicalName,
                table.PhysicalName,
                table.SchemaVersion,
                Descriptor = table.Descriptor?.RootElement.GetRawText()
            }, transaction),
            retryDeadlocks: transaction is null);

        InvalidateUnlessIn(transaction);
        return MapToTableMetadata(result);
    }

    public Task<TableMetadata?> GetTableByIdAsync(
        Guid tableId,
        bool includeColumns = false,
        CancellationToken cancellationToken = default)
        => DeadlockRetry.RunReadAsync(() => GetTableByIdOnceAsync(tableId, includeColumns, cancellationToken));

    private async Task<TableMetadata?> GetTableByIdOnceAsync(
        Guid tableId,
        bool includeColumns = false,
        CancellationToken cancellationToken = default)
    {
        if (includeColumns && Cacheable && _cache.TryGet(tableId, out var cached))
            return cached;

        var generation = _cache.Generation;
        await using var connection = await _connections.OpenSystemAsync(cancellationToken);
        return Kept(await ReadTableAsync(connection, "@TableId", new { TableId = tableId }, includeColumns), includeColumns, generation);
    }

    public Task<TableMetadata?> GetTableByNameAsync(
        Guid projectId,
        string logicalName,
        bool includeColumns = false,
        CancellationToken cancellationToken = default)
        => DeadlockRetry.RunReadAsync(() => GetTableByNameOnceAsync(projectId, logicalName, includeColumns, cancellationToken));

    private async Task<TableMetadata?> GetTableByNameOnceAsync(
        Guid projectId,
        string logicalName,
        bool includeColumns = false,
        CancellationToken cancellationToken = default)
    {
        // At most one row: (project_id, logical_name) is unique.
        const string tableId = "(SELECT table_id FROM morphdb._morph_tables WHERE project_id = @ProjectId AND logical_name = @LogicalName AND is_active = true)";

        if (includeColumns && Cacheable && _cache.TryGet(projectId, logicalName, out var cached))
            return cached;

        var generation = _cache.Generation;
        await using var connection = await _connections.OpenSystemAsync(cancellationToken);
        return Kept(await ReadTableAsync(connection, tableId, new { ProjectId = projectId, LogicalName = logicalName }, includeColumns), includeColumns, generation);
    }

    /// <summary>
    /// Whether a definition may come from the cache: not inside a unit of work, which may have changed the
    /// definition itself and not yet committed — what it reads must be what it wrote.
    /// </summary>
    private static bool Cacheable => !ConnectionScope.HasScope;

    private TableMetadata? Kept(TableMetadata? table, bool includeColumns, long generation)
    {
        if (table is not null && includeColumns && Cacheable)
            _cache.Keep(table, generation);

        return table;
    }

    /// <summary>
    /// A table's definition — the table row, and with <paramref name="includeColumns"/> its columns,
    /// relations and indexes — in one round trip: every part is selected by <paramref name="tableIdSql"/>,
    /// an expression naming the table's id, so no part waits for another's answer. A definition is read
    /// on every request that touches a table, so its parts are sent together rather than one after another.
    /// </summary>
    private static async Task<TableMetadata?> ReadTableAsync(NpgsqlConnection connection, string tableIdSql, object parameters, bool includeColumns)
    {
        var sql = $"""
            SELECT table_id, project_id, logical_name, physical_name, schema_version,
                   descriptor, is_active, created_at, updated_at
            FROM morphdb._morph_tables
            WHERE table_id = {tableIdSql} AND is_active = true;
            """;
        if (!includeColumns)
        {
            var only = await connection.QuerySingleOrDefaultAsync<TableRow>(sql, parameters);
            return only is null ? null : MapToTableMetadata(only);
        }

        sql += $"""

            {ColumnsSelect} WHERE table_id = {tableIdSql} AND is_active = true ORDER BY ordinal_position;
            {RelationsSelect} WHERE (r.source_table_id = {tableIdSql} OR r.target_table_id = {tableIdSql}) AND r.is_active = true ORDER BY r.created_at;
            {IndexesSelect} WHERE table_id = {tableIdSql} AND is_active = true ORDER BY created_at;
            """;

        await using var reader = await connection.QueryMultipleAsync(sql, parameters);
        var row = await reader.ReadSingleOrDefaultAsync<TableRow>();
        var columnRows = await reader.ReadAsync<ColumnRow>();
        var relationRows = await reader.ReadAsync<RelationRow>();
        var indexRows = await reader.ReadAsync<IndexRow>();
        if (row is null)
            return null;

        var relations = relationRows.Select(MapToRelationMetadata).ToList();
        var columns = AttachForeignKeyReferences(columnRows.Select(MapToColumnMetadata).ToList(), relations);
        return WithDetails(MapToTableMetadata(row), columns, relations, indexRows.Select(MapToIndexMetadata).ToList());
    }

    public Task<IReadOnlyList<TableMetadata>> ListTablesAsync(
        Guid projectId,
        bool includeColumns = false,
        CancellationToken cancellationToken = default)
        => DeadlockRetry.RunReadAsync(() => ListTablesOnceAsync(projectId, includeColumns, cancellationToken));

    private async Task<IReadOnlyList<TableMetadata>> ListTablesOnceAsync(
        Guid projectId,
        bool includeColumns = false,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT table_id, project_id, logical_name, physical_name, schema_version,
                   descriptor, is_active, created_at, updated_at
            FROM morphdb._morph_tables
            WHERE project_id = @ProjectId AND is_active = true
            ORDER BY created_at
            """;

        await using var connection = await _connections.OpenSystemAsync(cancellationToken);
        var rows = await connection.QueryAsync<TableRow>(sql, new { ProjectId = projectId });

        var tables = rows.Select(MapToTableMetadata).ToList();

        if (includeColumns)
        {
            for (var i = 0; i < tables.Count; i++)
            {
                tables[i] = await WithDetailsAsync(connection, tables[i]);
            }
        }

        return tables;
    }

    public async Task UpdateTableAsync(
        Guid tableId,
        string? logicalName,
        int newVersion,
        NpgsqlTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE morphdb._morph_tables
            SET logical_name = COALESCE(@LogicalName, logical_name),
                schema_version = @NewVersion,
                updated_at = NOW()
            WHERE table_id = @TableId
            """;

        await using var lease = await LeaseSystemAsync(transaction, cancellationToken);
        var connection = lease.Connection;
        await MetadataConstraintTranslation.AsDuplicateNameAsync(
            "Table",
            logicalName ?? string.Empty,
            () => connection.ExecuteAsync(sql, new { TableId = tableId, LogicalName = logicalName, NewVersion = newVersion }, transaction),
            retryDeadlocks: transaction is null);
        InvalidateUnlessIn(transaction);
    }

    /// <summary>
    /// Retires a table and everything that only existed as part of it.
    /// <para>
    /// This used to update the table row alone, which left its columns, its indexes and any
    /// relation touching it reading as live — metadata describing objects that no longer exist,
    /// since deleting a table drops the physical table and, with it, every index on it. A
    /// virtual-schema layer owns the hygiene of the physical world it hides, so leaving the
    /// wreckage marked active is that duty going unmet, not a harmless leftover.
    /// </para>
    /// <para>
    /// The statements run as one command, so PostgreSQL wraps them in a single implicit
    /// transaction: a table is never retired with its parts still live.
    /// </para>
    /// </summary>
    public async Task SoftDeleteTableAsync(
        Guid tableId,
        NpgsqlTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE morphdb._morph_tables
            SET is_active = false, updated_at = NOW()
            WHERE table_id = @TableId;

            UPDATE morphdb._morph_columns
            SET is_active = false
            WHERE table_id = @TableId AND is_active = true;

            UPDATE morphdb._morph_indexes
            SET is_active = false
            WHERE table_id = @TableId AND is_active = true;

            UPDATE morphdb._morph_relations
            SET is_active = false
            WHERE (source_table_id = @TableId OR target_table_id = @TableId) AND is_active = true;
            """;

        await using var lease = await LeaseSystemAsync(transaction, cancellationToken);
        var connection = lease.Connection;
        await connection.ExecuteAsync(sql, new { TableId = tableId }, transaction);
        InvalidateUnlessIn(transaction);
    }

    #endregion

    #region Column Operations

    public async Task<ColumnMetadata> InsertColumnAsync(
        ColumnMetadata column,
        NpgsqlTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            INSERT INTO morphdb._morph_columns
                (column_id, table_id, logical_name, physical_name, data_type, native_type,
                 is_nullable, is_unique, is_primary_key, is_indexed,
                 default_value, check_expr, ordinal_position, descriptor,
                 lookup_config, rollup_config, formula_config, computed_config)
            VALUES
                (@ColumnId, @TableId, @LogicalName, @PhysicalName, @DataType, @NativeType,
                 @IsNullable, @IsUnique, @IsPrimaryKey, @IsIndexed,
                 @DefaultValue, @CheckExpression, @OrdinalPosition, @Descriptor::jsonb,
                 @LookupConfig::jsonb, @RollupConfig::jsonb, @FormulaConfig::jsonb, @ComputedConfig::jsonb)
            RETURNING column_id, table_id, logical_name, physical_name, data_type, native_type,
                      is_nullable, is_unique, is_primary_key, is_indexed,
                      default_value, check_expr, ordinal_position, descriptor,
                      lookup_config, rollup_config, formula_config, computed_config, is_active
            """;

        await using var lease = await LeaseSystemAsync(transaction, cancellationToken);
        var connection = lease.Connection;
        var result = await MetadataConstraintTranslation.AsDuplicateNameAsync(
            "Column",
            column.LogicalName,
            () => connection.QuerySingleAsync<ColumnRow>(sql, new
            {
                column.ColumnId,
                column.TableId,
                column.LogicalName,
                column.PhysicalName,
                DataType = column.DataType.ToString(),
                column.NativeType,
                column.IsNullable,
                column.IsUnique,
                column.IsPrimaryKey,
                column.IsIndexed,
                column.DefaultValue,
                column.CheckExpression,
                column.OrdinalPosition,
                Descriptor = column.Descriptor?.RootElement.GetRawText(),
                LookupConfig = SerializeConfig(column.LookupConfig),
                RollupConfig = SerializeConfig(column.RollupConfig),
                FormulaConfig = SerializeConfig(column.FormulaConfig),
                ComputedConfig = SerializeConfig(column.ComputedConfig)
            }, transaction),
            retryDeadlocks: transaction is null);

        InvalidateUnlessIn(transaction);
        return MapToColumnMetadata(result);
    }

    public Task<ColumnMetadata?> GetColumnByIdAsync(
        Guid columnId,
        CancellationToken cancellationToken = default)
        => DeadlockRetry.RunReadAsync(() => GetColumnByIdOnceAsync(columnId, cancellationToken));

    private async Task<ColumnMetadata?> GetColumnByIdOnceAsync(
        Guid columnId,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT column_id, table_id, logical_name, physical_name, data_type, native_type,
                   is_nullable, is_unique, is_primary_key, is_indexed,
                   default_value, check_expr, ordinal_position, descriptor,
                   lookup_config, rollup_config, formula_config, computed_config, is_active
            FROM morphdb._morph_columns
            WHERE column_id = @ColumnId AND is_active = true
            """;

        await using var connection = await _connections.OpenSystemAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<ColumnRow>(sql, new { ColumnId = columnId });

        return row is null ? null : MapToColumnMetadata(row);
    }

    public Task<IReadOnlyList<ColumnMetadata>> GetColumnsByTableIdAsync(
        Guid tableId,
        CancellationToken cancellationToken = default)
        => DeadlockRetry.RunReadAsync(() => GetColumnsByTableIdOnceAsync(tableId, cancellationToken));

    private async Task<IReadOnlyList<ColumnMetadata>> GetColumnsByTableIdOnceAsync(
        Guid tableId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connections.OpenSystemAsync(cancellationToken);
        return await QueryColumnsByTableIdAsync(connection, tableId);
    }

    private static async Task<IReadOnlyList<ColumnMetadata>> QueryColumnsByTableIdAsync(NpgsqlConnection connection, Guid tableId)
    {
        var rows = await connection.QueryAsync<ColumnRow>(
            $"{ColumnsSelect} WHERE table_id = @TableId AND is_active = true ORDER BY ordinal_position", new { TableId = tableId });
        return rows.Select(MapToColumnMetadata).ToList();
    }

    public async Task<int> GetNextOrdinalPositionAsync(
        Guid tableId,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT COALESCE(MAX(ordinal_position), 0) + 1
            FROM morphdb._morph_columns
            WHERE table_id = @TableId AND is_active = true
            """;

        await using var connection = await _connections.OpenSystemAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<int>(sql, new { TableId = tableId });
    }

    public async Task UpdateColumnAsync(
        Guid columnId,
        string? logicalName,
        string? defaultValue,
        NpgsqlTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE morphdb._morph_columns
            SET logical_name = COALESCE(@LogicalName, logical_name),
                default_value = COALESCE(@DefaultValue, default_value)
            WHERE column_id = @ColumnId
            """;

        await using var lease = await LeaseSystemAsync(transaction, cancellationToken);
        var connection = lease.Connection;
        await connection.ExecuteAsync(sql, new { ColumnId = columnId, LogicalName = logicalName, DefaultValue = defaultValue }, transaction);
        InvalidateUnlessIn(transaction);
    }

    public async Task UpdateColumnMetadataAsync(
        Guid columnId,
        string? dataType,
        string? nativeType,
        bool? isNullable,
        bool? isUnique,
        string? checkExpression,
        NpgsqlTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE morphdb._morph_columns
            SET data_type = COALESCE(@DataType, data_type),
                native_type = COALESCE(@NativeType, native_type),
                is_nullable = COALESCE(@IsNullable, is_nullable),
                is_unique = COALESCE(@IsUnique, is_unique),
                check_expr = CASE WHEN @CheckExpressionProvided THEN @CheckExpression ELSE check_expr END
            WHERE column_id = @ColumnId
            """;

        await using var lease = await LeaseSystemAsync(transaction, cancellationToken);
        var connection = lease.Connection;
        await connection.ExecuteAsync(sql, new
        {
            ColumnId = columnId,
            DataType = dataType,
            NativeType = nativeType,
            IsNullable = isNullable,
            IsUnique = isUnique,
            CheckExpression = checkExpression,
            // A change that does not give a CHECK keeps the one the column has, whatever else it changes.
            CheckExpressionProvided = checkExpression is not null
        }, transaction);
        InvalidateUnlessIn(transaction);
    }

    public async Task SoftDeleteColumnAsync(
        Guid columnId,
        NpgsqlTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE morphdb._morph_columns
            SET is_active = false
            WHERE column_id = @ColumnId
            """;

        await using var lease = await LeaseSystemAsync(transaction, cancellationToken);
        var connection = lease.Connection;
        await connection.ExecuteAsync(sql, new { ColumnId = columnId }, transaction);
        InvalidateUnlessIn(transaction);
    }

    #endregion

    #region Index Operations

    public async Task<IndexMetadata> InsertIndexAsync(
        IndexMetadata index,
        NpgsqlTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        var columnsJson = JsonSerializer.Serialize(index.Columns.Select(c => new
        {
            column_id = c.ColumnId,
            logical_name = c.LogicalName,
            physical_name = c.PhysicalName,
            direction = c.Direction.ToString().ToLowerInvariant(),
            nulls_position = c.NullsPosition.ToString().ToLowerInvariant()
        }));

        const string sql = """
            INSERT INTO morphdb._morph_indexes
                (index_id, table_id, logical_name, physical_name, columns, index_type, is_unique, where_clause, descriptor)
            VALUES
                (@IndexId, @TableId, @LogicalName, @PhysicalName, @Columns::jsonb, @IndexType, @IsUnique, @WhereClause, @Descriptor::jsonb)
            RETURNING index_id, table_id, logical_name, physical_name, columns, index_type, is_unique, where_clause, descriptor, is_active, created_at
            """;

        await using var lease = await LeaseSystemAsync(transaction, cancellationToken);
        var connection = lease.Connection;
        var result = await MetadataConstraintTranslation.AsDuplicateNameAsync(
            "Index",
            index.LogicalName,
            () => connection.QuerySingleAsync<IndexRow>(sql, new
            {
                index.IndexId,
                index.TableId,
                index.LogicalName,
                index.PhysicalName,
                Columns = columnsJson,
                IndexType = index.IndexType.ToString().ToLowerInvariant(),
                index.IsUnique,
                index.WhereClause,
                Descriptor = index.Descriptor?.RootElement.GetRawText()
            }, transaction),
            retryDeadlocks: transaction is null);

        InvalidateUnlessIn(transaction);
        return MapToIndexMetadata(result);
    }

    public Task<IndexMetadata?> GetIndexByIdAsync(
        Guid indexId,
        CancellationToken cancellationToken = default)
        => DeadlockRetry.RunReadAsync(() => GetIndexByIdOnceAsync(indexId, cancellationToken));

    private async Task<IndexMetadata?> GetIndexByIdOnceAsync(
        Guid indexId,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT index_id, table_id, logical_name, physical_name, columns, index_type, is_unique, where_clause, descriptor, is_active, created_at
            FROM morphdb._morph_indexes
            WHERE index_id = @IndexId AND is_active = true
            """;

        await using var connection = await _connections.OpenSystemAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<IndexRow>(sql, new { IndexId = indexId });

        return row is null ? null : MapToIndexMetadata(row);
    }

    public Task<IReadOnlyList<IndexMetadata>> GetIndexesByTableIdAsync(
        Guid tableId,
        CancellationToken cancellationToken = default)
        => DeadlockRetry.RunReadAsync(() => GetIndexesByTableIdOnceAsync(tableId, cancellationToken));

    private async Task<IReadOnlyList<IndexMetadata>> GetIndexesByTableIdOnceAsync(
        Guid tableId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connections.OpenSystemAsync(cancellationToken);
        return await QueryIndexesByTableIdAsync(connection, tableId);
    }

    private static async Task<IReadOnlyList<IndexMetadata>> QueryIndexesByTableIdAsync(NpgsqlConnection connection, Guid tableId)
    {
        var rows = await connection.QueryAsync<IndexRow>(
            $"{IndexesSelect} WHERE table_id = @TableId AND is_active = true ORDER BY created_at", new { TableId = tableId });
        return rows.Select(MapToIndexMetadata).ToList();
    }

    public async Task SoftDeleteIndexAsync(
        Guid indexId,
        NpgsqlTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE morphdb._morph_indexes
            SET is_active = false
            WHERE index_id = @IndexId
            """;

        await using var lease = await LeaseSystemAsync(transaction, cancellationToken);
        var connection = lease.Connection;
        await connection.ExecuteAsync(sql, new { IndexId = indexId }, transaction);
        InvalidateUnlessIn(transaction);
    }

    #endregion

    #region Relation Operations

    public async Task<RelationMetadata> InsertRelationAsync(
        RelationMetadata relation,
        NpgsqlTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            INSERT INTO morphdb._morph_relations
                (relation_id, project_id, logical_name, source_table_id, source_column_id, target_table_id, target_column_id, relation_type, on_delete, on_update, descriptor, enforce_on_write, virtual_cascade, junction_table_id)
            VALUES
                (@RelationId, @ProjectId, @LogicalName, @SourceTableId, @SourceColumnId, @TargetTableId, @TargetColumnId, @RelationType, @OnDelete, @OnUpdate, @Descriptor::jsonb, @EnforceOnWrite, @VirtualCascade, @JunctionTableId)
            RETURNING relation_id, project_id, logical_name, source_table_id, source_column_id, target_table_id, target_column_id, relation_type, on_delete, on_update, descriptor, is_active, enforce_on_write, virtual_cascade, junction_table_id, created_at,
                   (SELECT jt.logical_name FROM morphdb._morph_tables jt WHERE jt.table_id = junction_table_id) AS junction_table_name
            """;

        await using var lease = await LeaseSystemAsync(transaction, cancellationToken);
        var connection = lease.Connection;
        var result = await connection.QuerySingleAsync<RelationRow>(sql, new
        {
            relation.RelationId,
            relation.ProjectId,
            relation.LogicalName,
            relation.SourceTableId,
            relation.SourceColumnId,
            relation.TargetTableId,
            relation.TargetColumnId,
            RelationType = relation.RelationType.ToString(),
            OnDelete = MapOnDeleteAction(relation.OnDelete),
            OnUpdate = MapOnUpdateAction(relation.OnUpdate),
            Descriptor = relation.Descriptor?.RootElement.GetRawText(),
            relation.EnforceOnWrite,
            relation.VirtualCascade,
            relation.JunctionTableId
        }, transaction);

        InvalidateUnlessIn(transaction);
        return MapToRelationMetadata(result);
    }

    public Task<RelationMetadata?> GetRelationByIdAsync(
        Guid relationId,
        CancellationToken cancellationToken = default)
        => DeadlockRetry.RunReadAsync(() => GetRelationByIdOnceAsync(relationId, cancellationToken));

    private async Task<RelationMetadata?> GetRelationByIdOnceAsync(
        Guid relationId,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT r.relation_id, r.project_id, r.logical_name, r.source_table_id, r.source_column_id, r.target_table_id, r.target_column_id, r.relation_type, r.on_delete, r.on_update, r.descriptor, r.is_active, r.enforce_on_write, r.virtual_cascade, r.junction_table_id, r.created_at,
                   jt.logical_name AS junction_table_name,
                   tt.logical_name AS target_table_name, tc.logical_name AS target_column_name
            FROM morphdb._morph_relations r
            LEFT JOIN morphdb._morph_tables tt ON tt.table_id = r.target_table_id
            LEFT JOIN morphdb._morph_tables jt ON jt.table_id = r.junction_table_id
            LEFT JOIN morphdb._morph_columns tc ON tc.column_id = r.target_column_id
            WHERE r.relation_id = @RelationId AND r.is_active = true
            """;

        await using var connection = await _connections.OpenSystemAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<RelationRow>(sql, new { RelationId = relationId });

        return row is null ? null : MapToRelationMetadata(row);
    }

    public Task<IReadOnlyList<RelationMetadata>> GetRelationsByTableIdAsync(
        Guid tableId,
        CancellationToken cancellationToken = default)
        => DeadlockRetry.RunReadAsync(() => GetRelationsByTableIdOnceAsync(tableId, cancellationToken));

    private async Task<IReadOnlyList<RelationMetadata>> GetRelationsByTableIdOnceAsync(
        Guid tableId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connections.OpenSystemAsync(cancellationToken);
        return await QueryRelationsByTableIdAsync(connection, tableId);
    }

    private static async Task<IReadOnlyList<RelationMetadata>> QueryRelationsByTableIdAsync(NpgsqlConnection connection, Guid tableId)
    {
        var rows = await connection.QueryAsync<RelationRow>(
            $"{RelationsSelect} WHERE (r.source_table_id = @TableId OR r.target_table_id = @TableId) AND r.is_active = true ORDER BY r.created_at", new { TableId = tableId });
        return rows.Select(MapToRelationMetadata).ToList();
    }

    public async Task SoftDeleteRelationAsync(
        Guid relationId,
        NpgsqlTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE morphdb._morph_relations
            SET is_active = false
            WHERE relation_id = @RelationId
            """;

        await using var lease = await LeaseSystemAsync(transaction, cancellationToken);
        var connection = lease.Connection;
        await connection.ExecuteAsync(sql, new { RelationId = relationId }, transaction);
        InvalidateUnlessIn(transaction);
    }

    #endregion

    #region Version Operations

    public async Task<int> GetCurrentVersionAsync(
        Guid tableId,
        NpgsqlTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT schema_version
            FROM morphdb._morph_tables
            WHERE table_id = @TableId
            """;

        await using var lease = await LeaseSystemAsync(transaction, cancellationToken);
        var connection = lease.Connection;
        return await connection.ExecuteScalarAsync<int>(sql, new { TableId = tableId }, transaction);
    }

    public async Task IncrementVersionAsync(
        Guid tableId,
        NpgsqlTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE morphdb._morph_tables
            SET schema_version = schema_version + 1, updated_at = NOW()
            WHERE table_id = @TableId
            """;

        await using var lease = await LeaseSystemAsync(transaction, cancellationToken);
        var connection = lease.Connection;
        await connection.ExecuteAsync(sql, new { TableId = tableId }, transaction);
        InvalidateUnlessIn(transaction);
    }

    #endregion

    #region Mapping Helpers

    private static TableMetadata WithColumns(TableMetadata table, IReadOnlyList<ColumnMetadata> columns) =>
        table with { Columns = columns };

    /// <summary>
    /// The table with its columns, relations and indexes, read on the connection the table row came from:
    /// one table's definition is one connection, not one per part — each open writes the session context,
    /// so reading the parts on their own connections cost a round trip apiece on every data call.
    /// </summary>
    private const string ColumnsSelect = """
        SELECT column_id, table_id, logical_name, physical_name, data_type, native_type,
               is_nullable, is_unique, is_primary_key, is_indexed,
               default_value, check_expr, ordinal_position, descriptor,
               lookup_config, rollup_config, formula_config, computed_config, is_active
        FROM morphdb._morph_columns
        """;

    private const string RelationsSelect = """
        SELECT r.relation_id, r.project_id, r.logical_name, r.source_table_id, r.source_column_id, r.target_table_id, r.target_column_id, r.relation_type, r.on_delete, r.on_update, r.descriptor, r.is_active, r.enforce_on_write, r.virtual_cascade, r.junction_table_id, r.created_at,
                   jt.logical_name AS junction_table_name,
               tt.logical_name AS target_table_name, tc.logical_name AS target_column_name
        FROM morphdb._morph_relations r
        LEFT JOIN morphdb._morph_tables tt ON tt.table_id = r.target_table_id
            LEFT JOIN morphdb._morph_tables jt ON jt.table_id = r.junction_table_id
        LEFT JOIN morphdb._morph_columns tc ON tc.column_id = r.target_column_id
        """;

    private const string IndexesSelect = """
        SELECT index_id, table_id, logical_name, physical_name, columns, index_type, is_unique, where_clause, descriptor, is_active, created_at
        FROM morphdb._morph_indexes
        """;

    private static async Task<TableMetadata> WithDetailsAsync(NpgsqlConnection connection, TableMetadata table)
    {
        var columns = await QueryColumnsByTableIdAsync(connection, table.TableId);
        var relations = await QueryRelationsByTableIdAsync(connection, table.TableId);
        columns = AttachForeignKeyReferences(columns, relations);
        return WithDetails(table, columns, relations, await QueryIndexesByTableIdAsync(connection, table.TableId));
    }

    private static TableMetadata WithDetails(
        TableMetadata table,
        IReadOnlyList<ColumnMetadata> columns,
        IReadOnlyList<RelationMetadata> relations,
        IReadOnlyList<IndexMetadata> indexes) =>
        table with { Columns = columns, Relations = relations, Indexes = indexes };

    /// <summary>
    /// Attaches FK reference metadata to columns that participate as source columns in relations.
    /// </summary>
    private static IReadOnlyList<ColumnMetadata> AttachForeignKeyReferences(
        IReadOnlyList<ColumnMetadata> columns,
        IReadOnlyList<RelationMetadata> relations)
    {
        if (relations.Count == 0)
            return columns;

        // Build a lookup from source column ID to relation
        var sourceColRelations = new Dictionary<Guid, RelationMetadata>();
        foreach (var rel in relations)
        {
            // Only include relations where this table is the source
            sourceColRelations.TryAdd(rel.SourceColumnId, rel);
        }

        if (sourceColRelations.Count == 0)
            return columns;

        // Find target column logical names by looking at columns (may be in same table for self-ref)
        var columnIdToLogicalName = columns.ToDictionary(c => c.ColumnId, c => c.LogicalName);

        var result = new List<ColumnMetadata>(columns.Count);
        foreach (var col in columns)
        {
            if (sourceColRelations.TryGetValue(col.ColumnId, out var rel))
            {
                // Target column name: use stored name if available, otherwise fall back to column ID lookup
                var targetColumnName = rel.TargetColumnName ?? "_id";

                result.Add(new ColumnMetadata
                {
                    ColumnId = col.ColumnId,
                    TableId = col.TableId,
                    LogicalName = col.LogicalName,
                    PhysicalName = col.PhysicalName,
                    DataType = col.DataType,
                    NativeType = col.NativeType,
                    IsNullable = col.IsNullable,
                    IsUnique = col.IsUnique,
                    IsPrimaryKey = col.IsPrimaryKey,
                    IsIndexed = col.IsIndexed,
                    IsSystemColumn = col.IsSystemColumn,
                    DefaultValue = col.DefaultValue,
                    CheckExpression = col.CheckExpression,
                    OrdinalPosition = col.OrdinalPosition,
                    Descriptor = col.Descriptor,
                    IsActive = col.IsActive,
                    IsRequired = col.IsRequired,
                    DefaultType = col.DefaultType,
                    EnforceUniqueOnWrite = col.EnforceUniqueOnWrite,
                    ComputedConfig = col.ComputedConfig,
                    LookupConfig = col.LookupConfig,
                    RollupConfig = col.RollupConfig,
                    FormulaConfig = col.FormulaConfig,
                    ForeignKey = new ForeignKeyReference
                    {
                        RelationId = rel.RelationId,
                        TargetTable = rel.TargetTableName ?? rel.TargetTableId.ToString(),
                        TargetColumn = targetColumnName,
                        RelationType = rel.RelationType,
                        OnDelete = rel.OnDelete
                    }
                });
            }
            else
            {
                result.Add(col);
            }
        }

        return result;
    }

    private static TableMetadata MapToTableMetadata(TableRow row)
    {
        var descriptor = row.descriptor is not null ? JsonDocument.Parse(row.descriptor) : null;

        // Restore system column options from descriptor
        var sc = descriptor?.RootElement.TryGetProperty("systemColumns", out var sysEl) == true ? sysEl : (JsonElement?)null;
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (descriptor?.RootElement.TryGetProperty("metadata", out var metaEl) == true && metaEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in metaEl.EnumerateObject())
            {
                metadata[entry.Name] = entry.Value.GetString() ?? "";
            }
        }

        return new TableMetadata
        {
            TableId = row.table_id,
            ProjectId = row.project_id,
            LogicalName = row.logical_name,
            PhysicalName = row.physical_name,
            SchemaVersion = row.schema_version,
            Descriptor = descriptor,
            Metadata = metadata,
            IsActive = row.is_active,
            CreatedAt = row.created_at,
            UpdatedAt = row.updated_at,
            TimestampsEnabled = GetBool(sc, "timestamps", true),
            VersioningEnabled = GetBool(sc, "versioning"),
            AuditFieldsEnabled = GetBool(sc, "auditFields"),
            SoftDeleteEnabled = GetBool(sc, "softDelete"),
            OwnershipEnabled = GetBool(sc, "ownership"),
            HierarchyEnabled = GetBool(sc, "hierarchy"),
            SourceTrackingEnabled = GetBool(sc, "sourceTracking"),
            RowStateEnabled = GetBool(sc, "rowState")
        };

        static bool GetBool(JsonElement? parent, string property, bool defaultValue = false)
        {
            if (parent is null)
                return defaultValue;
            return parent.Value.TryGetProperty(property, out var prop) ? prop.GetBoolean() : defaultValue;
        }
    }

    private static ColumnMetadata MapToColumnMetadata(ColumnRow row) => new()
    {
        ColumnId = row.column_id,
        TableId = row.table_id,
        LogicalName = row.logical_name,
        PhysicalName = row.physical_name,
        DataType = Enum.Parse<MorphDataType>(row.data_type, ignoreCase: true),
        NativeType = row.native_type,
        IsNullable = row.is_nullable,
        IsUnique = row.is_unique,
        IsPrimaryKey = row.is_primary_key,
        IsIndexed = row.is_indexed,
        DefaultValue = row.default_value,
        CheckExpression = row.check_expr,
        // Not stored: a system column is one by its name, as when it was created.
        IsSystemColumn = SystemColumns.IsSystemColumn(row.logical_name),
        OrdinalPosition = row.ordinal_position,
        Descriptor = row.descriptor is not null ? JsonDocument.Parse(row.descriptor) : null,
        LookupConfig = DeserializeConfig<LookupColumnConfig>(row.lookup_config),
        RollupConfig = DeserializeConfig<RollupColumnConfig>(row.rollup_config),
        FormulaConfig = DeserializeConfig<FormulaColumnConfig>(row.formula_config),
        ComputedConfig = DeserializeConfig<ComputedColumnConfig>(row.computed_config),
        IsActive = row.is_active
    };

    private static IndexMetadata MapToIndexMetadata(IndexRow row)
    {
        var columnsDoc = JsonDocument.Parse(row.columns);
        var columns = columnsDoc.RootElement.EnumerateArray()
            .Select(elem =>
            {
                var physicalName = elem.GetProperty("physical_name").GetString()!;
                // The writer has recorded the column's logical name since v0.2.1; a row written before that lacks it, and
                // is no longer read as if the physical name were the logical one (a different name to everything that
                // addresses the index's columns). It is refused with the way to rewrite it.
                var logicalName = elem.TryGetProperty("logical_name", out var ln) && ln.GetString() is { } named
                    ? named
                    : throw new InvalidOperationException(
                        $"The index '{row.logical_name}' was stored by a version before MorphDB 0.2.1, which recorded no logical name for its columns, "
                        + "and is no longer read. Drop and recreate the index with a release that still reads it (0.36.x), then upgrade.");

                return new IndexColumnInfo
                {
                    ColumnId = elem.GetProperty("column_id").GetGuid(),
                    LogicalName = logicalName,
                    PhysicalName = physicalName,
                    Direction = Enum.Parse<SortDirection>(elem.GetProperty("direction").GetString()!, ignoreCase: true),
                    NullsPosition = Enum.Parse<NullsPosition>(elem.GetProperty("nulls_position").GetString()!, ignoreCase: true)
                };
            })
            .ToList();

        return new IndexMetadata
        {
            IndexId = row.index_id,
            TableId = row.table_id,
            LogicalName = row.logical_name,
            PhysicalName = row.physical_name,
            Columns = columns,
            IndexType = Enum.Parse<IndexType>(row.index_type, ignoreCase: true),
            IsUnique = row.is_unique,
            WhereClause = row.where_clause,
            Descriptor = row.descriptor is not null ? JsonDocument.Parse(row.descriptor) : null,
            IsActive = row.is_active
        };
    }

    private static RelationMetadata MapToRelationMetadata(RelationRow row) => new()
    {
        RelationId = row.relation_id,
        ProjectId = row.project_id,
        LogicalName = row.logical_name,
        SourceTableId = row.source_table_id,
        SourceColumnId = row.source_column_id,
        TargetTableId = row.target_table_id,
        TargetColumnId = row.target_column_id,
        RelationType = Enum.Parse<RelationType>(row.relation_type, ignoreCase: true),
        OnDelete = ParseOnDeleteAction(row.on_delete),
        OnUpdate = ParseOnUpdateAction(row.on_update),
        Descriptor = row.descriptor is not null ? JsonDocument.Parse(row.descriptor) : null,
        IsActive = row.is_active,
        EnforceOnWrite = row.enforce_on_write,
        VirtualCascade = row.virtual_cascade,
        JunctionTableId = row.junction_table_id,
        JunctionTableName = row.junction_table_name,
        TargetTableName = row.target_table_name,
        TargetColumnName = row.target_column_name
    };

    private static string MapOnDeleteAction(OnDeleteAction action) => action switch
    {
        OnDeleteAction.NoAction => "NO ACTION",
        OnDeleteAction.Cascade => "CASCADE",
        OnDeleteAction.SetNull => "SET NULL",
        OnDeleteAction.SetDefault => "SET DEFAULT",
        OnDeleteAction.Restrict => "RESTRICT",
        _ => "NO ACTION"
    };

    private static string MapOnUpdateAction(OnUpdateAction action) => action switch
    {
        OnUpdateAction.NoAction => "NO ACTION",
        OnUpdateAction.Cascade => "CASCADE",
        OnUpdateAction.SetNull => "SET NULL",
        OnUpdateAction.SetDefault => "SET DEFAULT",
        OnUpdateAction.Restrict => "RESTRICT",
        _ => "NO ACTION"
    };

    private static OnDeleteAction ParseOnDeleteAction(string value) => value.ToUpperInvariant() switch
    {
        "NO ACTION" => OnDeleteAction.NoAction,
        "CASCADE" => OnDeleteAction.Cascade,
        "SET NULL" => OnDeleteAction.SetNull,
        "SET DEFAULT" => OnDeleteAction.SetDefault,
        "RESTRICT" => OnDeleteAction.Restrict,
        _ => OnDeleteAction.NoAction
    };

    private static OnUpdateAction ParseOnUpdateAction(string value) => value.ToUpperInvariant() switch
    {
        "NO ACTION" => OnUpdateAction.NoAction,
        "CASCADE" => OnUpdateAction.Cascade,
        "SET NULL" => OnUpdateAction.SetNull,
        "SET DEFAULT" => OnUpdateAction.SetDefault,
        "RESTRICT" => OnUpdateAction.Restrict,
        _ => OnUpdateAction.NoAction
    };

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    internal static string? SerializeConfig<T>(T? config) where T : class
        => config is null ? null : JsonSerializer.Serialize(config, s_jsonOptions);

    internal static T? DeserializeConfig<T>(string? json) where T : class
        => string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<T>(json, s_jsonOptions);

    #endregion

    #region Row Types

    /// <summary>
    /// Dapper-compatible row type for table metadata.
    /// Uses parameterless constructor and public setters for Dapper materialization.
    /// </summary>
    private sealed class TableRow
    {
        public Guid table_id { get; set; }
        public Guid project_id { get; set; }
        public string logical_name { get; set; } = "";
        public string physical_name { get; set; } = "";
        public int schema_version { get; set; }
        public string? descriptor { get; set; }
        public bool is_active { get; set; }
        public DateTimeOffset created_at { get; set; }
        public DateTimeOffset updated_at { get; set; }
    }

    /// <summary>
    /// Dapper-compatible row type for column metadata.
    /// </summary>
    private sealed class ColumnRow
    {
        public Guid column_id { get; set; }
        public Guid table_id { get; set; }
        public string logical_name { get; set; } = "";
        public string physical_name { get; set; } = "";
        public string data_type { get; set; } = "";
        public string native_type { get; set; } = "";
        public bool is_nullable { get; set; }
        public bool is_unique { get; set; }
        public bool is_primary_key { get; set; }
        public bool is_indexed { get; set; }
        public string? default_value { get; set; }
        public string? check_expr { get; set; }
        public int ordinal_position { get; set; }
        public string? descriptor { get; set; }
        public string? lookup_config { get; set; }
        public string? rollup_config { get; set; }
        public string? formula_config { get; set; }
        public string? computed_config { get; set; }
        public bool is_active { get; set; }
    }

    /// <summary>
    /// Dapper-compatible row type for index metadata.
    /// </summary>
    private sealed class IndexRow
    {
        public Guid index_id { get; set; }
        public Guid table_id { get; set; }
        public string logical_name { get; set; } = "";
        public string physical_name { get; set; } = "";
        public string columns { get; set; } = "";
        public string index_type { get; set; } = "";
        public bool is_unique { get; set; }
        public string? where_clause { get; set; }
        public string? descriptor { get; set; }
        public bool is_active { get; set; }
        public bool enforce_on_write { get; set; }
        public bool virtual_cascade { get; set; }
        public DateTimeOffset created_at { get; set; }
    }

    /// <summary>
    /// Dapper-compatible row type for relation metadata.
    /// </summary>
    private sealed class RelationRow
    {
        public Guid relation_id { get; set; }
        public Guid project_id { get; set; }
        public string logical_name { get; set; } = "";
        public Guid source_table_id { get; set; }
        public Guid source_column_id { get; set; }
        public Guid target_table_id { get; set; }
        public Guid target_column_id { get; set; }
        public string relation_type { get; set; } = "";
        public string on_delete { get; set; } = "";
        public string on_update { get; set; } = "";
        public string? descriptor { get; set; }
        public bool is_active { get; set; }
        public bool enforce_on_write { get; set; }
        public bool virtual_cascade { get; set; }
        public Guid? junction_table_id { get; set; }
        public string? junction_table_name { get; set; }
        public DateTimeOffset created_at { get; set; }
        public string? target_table_name { get; set; }
        public string? target_column_name { get; set; }
    }

    #endregion
}
