using System.Dynamic;
using Dapper;
using Microsoft.Extensions.Options;
using MorphDB.Core.Abstractions;
using MorphDB.Core.Exceptions;
using MorphDB.Core.Models;
using MorphDB.Core.Pipeline;
using MorphDB.Core.Security;
using MorphDB.Npgsql.Dml;
using MorphDB.Npgsql.Infrastructure;
using MorphDB.Npgsql.Query;
using MorphDB.Npgsql.Repositories;
using MorphDB.Npgsql.Security;
using Npgsql;

namespace MorphDB.Npgsql.Services;

/// <summary>
/// PostgreSQL implementation of IMorphDataService.
/// Handles CRUD operations with logical-to-physical name translation.
/// </summary>
public sealed class PostgresDataService : IMorphDataService
{
    private readonly MorphConnectionFactory _connections;
    private readonly PostgresUnitOfWorkFactory _units;
    private readonly IMetadataRepository _metadataRepository;
    private readonly IWritePipeline _writePipeline;
    private readonly ILookupResolver? _lookupResolver;
    private readonly IRollupResolver? _rollupResolver;
    private readonly IFormulaResolver? _formulaResolver;
    private readonly string _primaryKeyLogicalName;
    private readonly ISecurityContextAccessor? _securityContext;

    /// <summary>
    /// Creates a new PostgresDataService.
    /// </summary>
    public PostgresDataService(
        MorphConnectionFactory connections,
        IMetadataRepository metadataRepository,
        IWritePipeline writePipeline,
        ILookupResolver? lookupResolver = null,
        IRollupResolver? rollupResolver = null,
        IFormulaResolver? formulaResolver = null,
        string primaryKeyLogicalName = "id",
        ISecurityContextAccessor? securityContext = null)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _units = new PostgresUnitOfWorkFactory(connections);
        _metadataRepository = metadataRepository ?? throw new ArgumentNullException(nameof(metadataRepository));
        _writePipeline = writePipeline ?? throw new ArgumentNullException(nameof(writePipeline));
        _lookupResolver = lookupResolver;
        _rollupResolver = rollupResolver;
        _formulaResolver = formulaResolver;
        _primaryKeyLogicalName = primaryKeyLogicalName;
        _securityContext = securityContext;
    }

    /// <inheritdoc />
    public IMorphQueryBuilder Query(Guid projectId) => QueryBuilder(projectId);

    private MorphQueryBuilder QueryBuilder(Guid projectId)
    {
        return new MorphQueryBuilder(
            _connections,
            _metadataRepository,
            projectId,
            _lookupResolver,
            _rollupResolver,
            _formulaResolver);
    }

    /// <inheritdoc />
    public async Task<IDictionary<string, object?>?> GetByIdAsync(
        Guid projectId,
        string tableName,
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var table = await OpenTableAsync(projectId, tableName, cancellationToken);
        return await table.GetByIdAsync(id, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ITableRecordReader> OpenTableAsync(
        Guid projectId,
        string tableName,
        CancellationToken cancellationToken = default)
    {
        var table = await GetTableWithColumnsAsync(projectId, tableName, cancellationToken);
        return new TableRecordReader(this, projectId, tableName, table, GetPrimaryKeyColumn(table));
    }

    private sealed class TableRecordReader(PostgresDataService service, Guid projectId, string tableName, TableMetadata table, ColumnMetadata idColumn) : ITableRecordReader
    {
        public string TableName => tableName;

        // One record is a query narrowed to its id, not a statement of its own: a separate path is
        // how a single read came to skip row-level security and leave out every lookup, rollup and
        // formula value the same row carries when it is listed.
        public Task<IDictionary<string, object?>?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            service.QueryBuilder(projectId)
                .From(tableName, table)
                .SelectAll()
                .Where(idColumn.LogicalName, FilterOperator.Equals, id)
                .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IDictionary<string, object?>> InsertAsync(
        Guid projectId,
        string tableName,
        IDictionary<string, object?> data,
        CancellationToken cancellationToken = default)
    {
        // Every write goes through the pipeline. This service used to build its own SQL, which made
        // it a second door past every validator and transformer: batch, seed, transaction and
        // GraphQL callers got no virtual constraints and silent unknown-field drops. One door now.
        var table = await GetTableWithColumnsAsync(projectId, tableName, cancellationToken);
        var result = await _writePipeline.InsertAsync(projectId, table, data, null, cancellationToken);
        return UnwrapOrThrow(result, tableName);
    }

    /// <inheritdoc />
    public async Task<IDictionary<string, object?>> UpdateAsync(
        Guid projectId,
        string tableName,
        Guid id,
        IDictionary<string, object?> data,
        CancellationToken cancellationToken = default)
    {
        var table = await GetTableWithColumnsAsync(projectId, tableName, cancellationToken);
        var result = await _writePipeline.UpdateAsync(projectId, table, id, data, null, null, cancellationToken);
        if (!result.Success && result.Errors.Any(e => e.Code == ValidationErrorCodes.NotFound))
            throw new NotFoundException($"Record with id '{id}' not found in table '{tableName}'");
        return UnwrapOrThrow(result, tableName);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(
        Guid projectId,
        string tableName,
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var table = await GetTableWithColumnsAsync(projectId, tableName, cancellationToken);
        var result = await _writePipeline.DeleteAsync(projectId, table, id, null, null, cancellationToken);
        // The historical contract: false for a record that was not there, not an exception.
        return result.Success;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<IDictionary<string, object?>>> InsertBatchAsync(
        Guid projectId,
        string tableName,
        IReadOnlyList<IDictionary<string, object?>> records,
        CancellationToken cancellationToken = default)
    {
        if (records.Count == 0)
            return Array.Empty<IDictionary<string, object?>>();

        var table = await GetTableWithColumnsAsync(projectId, tableName, cancellationToken);

        // Through the pipeline as one batch, atomic as one unit of work — or as part of the one the
        // caller is already in. The first failed row ends it, and the unit undoes the rows before it.
        await using var unit = _units.Begin();
        var results = await _writePipeline.InsertBatchAsync(projectId, table, records, null, cancellationToken);
        if (results.Count > 0 && !results[^1].Success)
        {
            throw RecordRefused(results.Count - 1, results[^1].Errors);
        }

        var rows = results.Select(result => result.Data ?? new Dictionary<string, object?>()).ToList();

        await unit.CommitAsync(cancellationToken);
        return rows;
    }

    /// <inheritdoc />
    public async Task<int> UpdateBatchAsync(
        Guid projectId,
        string tableName,
        IDictionary<string, object?> data,
        IMorphQuery whereClause,
        CancellationToken cancellationToken = default)
    {
        var table = await GetTableWithColumnsAsync(projectId, tableName, cancellationToken);

        // Map logical names to physical and prepare parameters. Unlike the pipeline executor's
        // historical skip, this service's Prepare* rejects unknown columns outright — the bulk
        // UPDATE door never silently dropped fields (pinned by ErrorSurfaceContractTests).
        var (setColumns, values) = PrepareUpdateParameters(data, table.Columns);

        // The change meets the table's CHECK constraints before any row is touched. They are kept by the
        // write pipeline, not by the database, so a statement of this door's own never met them: a bulk
        // update set `qty` to -1 under `qty >= 0` and every row it matched took it. Required, unique and
        // reference constraints are physical and refuse in the statement itself, so only the CHECKs run
        // here. A CHECK that compares the changed column with one the request does not carry is judged
        // on each row the statement writes (below), the way a single update judges it.
        var checkOnly = new WriteOptions
        {
            ValidateRequired = false,
            ValidateForeignKeys = false,
            ValidateUnique = false,
            ValidateCheck = true,
            ApplyDefaults = false,
            ApplyTimestamps = false,
            ApplyVersion = false,
            ApplyAuditFields = false,
        };
        var checkResult = await _writePipeline.ValidateAsync(projectId, table, data, WriteOperationType.Update, checkOnly, cancellationToken);
        UnwrapOrThrow(checkResult, tableName);

        // Get physical WHERE clause SQL from the query
        var (whereSql, whereParams) = await whereClause.GetPhysicalWhereClauseAsync(cancellationToken);

        // Merge parameters. The SET values are named set0, set1, … and the WHERE bindings p0, p1, … —
        // when both used p{n}, the filter's value overwrote the one being written, so a bulk update set
        // its rows to the value it had filtered on. A collision is a defect, not something to resolve.
        var valuesDict = (IDictionary<string, object?>)values;
        foreach (var (key, value) in whereParams)
        {
            if (!valuesDict.TryAdd(key, value))
            {
                throw new InvalidOperationException($"Bulk update parameter '{key}' is bound twice.");
            }
        }

        // On a soft-delete table a bulk update writes the rows a list shows, not the marked ones.
        if (table.SoftDeleteEnabled)
        {
            whereSql = $"({whereSql}) AND {SystemColumns.DeletedAt} IS NULL";
        }

        if (setColumns.Count > 0)
        {
            setColumns = WithSystemColumns(table, setColumns, valuesDict);
        }

        var sql = DmlBuilder.BuildBatchUpdate(table.PhysicalName, setColumns, whereSql);

        try
        {
            var split = Pipeline.Validators.CheckValidator.SplitChecks(table, data);
            if (split.Count > 0)
            {
                return await UpdateHoldingChecksAsync(table, split, data, sql, values, tableName, cancellationToken);
            }

            await using var lease = await _connections.LeaseAsync(cancellationToken);
            return await lease.RunAsync((db, tx) => db.ExecuteAsync(
                new CommandDefinition(sql, values, transaction: tx, cancellationToken: cancellationToken)));
        }
        catch (PostgresException pg) when (Pipeline.PostgresWriteRefusal.IsCallersMistake(pg))
        {
            // Rows a policy keeps from the caller are simply not matched; a policy refusal here is the
            // other case — the update would turn a row the caller may update into one a policy does
            // not admit. A physical constraint (a NULL into a required column, a duplicate, a key a
            // reference needs) is the caller's mistake as on a single write.
            throw Pipeline.PostgresWriteRefusal.Translate(pg, table);
        }
    }


    /// <summary>
    /// Runs a bulk update whose change names only some of the columns a CHECK compares: <c>hi &gt;= lo</c> with only
    /// <c>hi</c> set has no answer from the request alone, and the rows differ. The statement returns the columns the
    /// CHECKs read of each row it wrote, and the first row that breaks one undoes the whole statement. Judging the
    /// rows as written, under their locks, is what holds against another write to the other column.
    /// </summary>
    private async Task<int> UpdateHoldingChecksAsync(
        TableMetadata table,
        List<ColumnMetadata> checks,
        IDictionary<string, object?> data,
        string sql,
        object values,
        string tableName,
        CancellationToken cancellationToken)
    {
        var read = Pipeline.Validators.CheckValidator.ColumnsRead(table, checks);
        var returning = $"{sql} RETURNING {string.Join(", ", read.Select(c => c.PhysicalName))}";

        var (updated, broken) = await _units.RunAsync<(int Updated, string? Broken)>(
            async () =>
            {
                var count = 0;
                await using var lease = await _connections.LeaseAsync(cancellationToken);
                await foreach (var row in lease.StreamAsync((db, tx) => db.QueryUnbufferedAsync<dynamic>(returning, values, tx), cancellationToken))
                {
                    Dictionary<string, object?> written = Infrastructure.RowMapper.MapToLogicalDictionary(row, table.Columns);
                    if (Pipeline.Validators.CheckValidator.Violations(table, checks, data, written).FirstOrDefault() is { } violation)
                    {
                        return (count, violation.Message);
                    }

                    count++;
                }

                return (count, null);
            },
            result => result.Broken is null,
            cancellationToken);

        return broken is null ? updated : throw new ValidationException($"Write to table '{tableName}' failed: {broken}");
    }

    /// <summary>
    /// The system columns a single update applies (TimestampApplier, VersionApplier, AuditFieldApplier),
    /// written into the one statement a bulk update runs: <c>_updated_at</c> moves to now, <c>_version</c>
    /// moves one on, <c>_updated_by</c> is the caller. A value the request itself gave for one of them
    /// is replaced, as the pipeline replaces it. Without this the rows changed but kept the version and
    /// time a reader compares against.
    /// </summary>
    private List<(string ColumnName, string ParameterName)> WithSystemColumns(
        TableMetadata table,
        List<(string ColumnName, string ParameterName)> setColumns,
        IDictionary<string, object?> values)
    {
        ColumnMetadata? Find(string logical) => table.Columns.FirstOrDefault(c => c.LogicalName == logical);
        var system = new List<(string ColumnName, string ParameterName)>();

        if (table.TimestampsEnabled && Find(SystemColumns.UpdatedAt) is { } updatedAt)
        {
            // The clock every other write takes the time from: with the database's, a row changed twice could go back in time.
            system.Add((updatedAt.PhysicalName, "@__updatedAt"));
            values["__updatedAt"] = DateTimeOffset.UtcNow;
        }

        if (table.VersioningEnabled && Find(SystemColumns.Version) is { } version)
            system.Add((version.PhysicalName, $"{version.PhysicalName} + 1"));

        var actor = _securityContext?.ContextOrNull?.UserId;
        if (table.AuditFieldsEnabled && actor is not null && Find(SystemColumns.UpdatedBy) is { } updatedBy)
        {
            system.Add((updatedBy.PhysicalName, "@__updatedBy"));
            values["__updatedBy"] = TypeMapper.ToDbValue(actor, updatedBy.DataType);
        }

        var replaced = system.Select(s => s.ColumnName).ToHashSet();
        return [.. setColumns.Where(s => !replaced.Contains(s.ColumnName)), .. system];
    }

    /// <inheritdoc />
    public async Task<int> DeleteBatchAsync(
        Guid projectId,
        string tableName,
        IMorphQuery whereClause,
        CancellationToken cancellationToken = default)
    {
        var table = await GetTableWithColumnsAsync(projectId, tableName, cancellationToken);

        // Get physical WHERE clause SQL from the query
        var (whereSql, whereParams) = await whereClause.GetPhysicalWhereClauseAsync(cancellationToken);

        var where = string.IsNullOrEmpty(whereSql) ? null : $"({whereSql})";
        string sql;
        var parameters = new DynamicParameters(whereParams);
        if (table.SoftDeleteEnabled)
        {
            // A soft-delete table marks rows instead of removing them -- the same meaning a delete by
            // id has (SoftDeleteApplier). Rows already marked are not marked again, so the count is
            // of rows this request deleted. _deleted_by is set as the single delete sets it: with
            // audit fields on and a known caller.
            var set = $"{SystemColumns.DeletedAt} = @__deletedAt";
            parameters.Add("__deletedAt", DateTimeOffset.UtcNow);
            var actor = _securityContext?.ContextOrNull?.UserId;
            var deletedBy = table.Columns.FirstOrDefault(c => c.LogicalName == SystemColumns.DeletedBy);
            if (table.AuditFieldsEnabled && actor is not null && deletedBy is not null)
            {
                set += $", {deletedBy.PhysicalName} = @__deletedBy";
                parameters.Add("__deletedBy", TypeMapper.ToDbValue(actor, deletedBy.DataType));
            }

            var notYet = $"{SystemColumns.DeletedAt} IS NULL";
            sql = $"UPDATE {table.PhysicalName} SET {set} WHERE {(where is null ? notYet : $"{where} AND {notYet}")}";
        }
        else
        {
            sql = where is null ? $"DELETE FROM {table.PhysicalName}" : $"DELETE FROM {table.PhysicalName} WHERE {where}";
        }

        await using var lease = await _connections.LeaseAsync(cancellationToken);
        try
        {
            return await lease.RunAsync((db, tx) => db.ExecuteAsync(
                new CommandDefinition(sql, parameters, cancellationToken: cancellationToken)));
        }
        catch (PostgresException pg) when (Pipeline.PostgresWriteRefusal.IsCallersMistake(pg))
        {
            // One statement: a row still referenced refuses the whole delete, and nothing is deleted.
            throw Pipeline.PostgresWriteRefusal.Translate(pg, table);
        }
    }

    private static string ExtractWhereClause(IMorphQuery query)
    {
        // Get full SQL and extract WHERE clause
        var fullSql = query.ToSql();
        var whereIndex = fullSql.IndexOf("WHERE", StringComparison.OrdinalIgnoreCase);
        if (whereIndex < 0)
            return "";

        // Find the end of WHERE clause (before ORDER BY, LIMIT, etc.)
        var endKeywords = new[] { "ORDER BY", "GROUP BY", "HAVING", "LIMIT", "OFFSET" };
        var endIndex = fullSql.Length;

        foreach (var keyword in endKeywords)
        {
            var keywordIndex = fullSql.IndexOf(keyword, whereIndex, StringComparison.OrdinalIgnoreCase);
            if (keywordIndex > 0 && keywordIndex < endIndex)
            {
                endIndex = keywordIndex;
            }
        }

        // Extract the WHERE clause and strip the "WHERE" keyword since BuildBatchUpdate adds it
        var whereClause = fullSql[whereIndex..endIndex].Trim();
        if (whereClause.StartsWith("WHERE", StringComparison.OrdinalIgnoreCase))
        {
            whereClause = whereClause[5..].TrimStart(); // Remove "WHERE" and leading whitespace
        }

        return whereClause;
    }

    /// <inheritdoc />
    public async Task<UpsertResult> UpsertAsync(
        Guid projectId,
        string tableName,
        IDictionary<string, object?> data,
        string[] keyColumns,
        CancellationToken cancellationToken = default)
    {
        var table = await GetTableWithColumnsAsync(projectId, tableName, cancellationToken);
        var result = await _writePipeline.UpsertAsync(projectId, table, data, keyColumns, null, cancellationToken);
        return new UpsertResult(UnwrapOrThrow(result, tableName), result.Inserted ?? false);
    }

    #region Private Helper Methods

    /// <summary>
    /// This interface reports failure by exception; the pipeline reports it as data. The seam
    /// translates: pipeline validation errors become the ValidationException callers of this
    /// service have always received.
    /// </summary>
    /// <summary>
    /// A batch row that failed validation, named by its position in the request the way ASP.NET Core
    /// names a collection item's field: <c>[3].email</c>, or <c>[3]</c> when the failure names no one field.
    /// </summary>
    private static ValidationException RecordRefused(int index, IReadOnlyList<ValidationError> errors) =>
        errors.Count == 1 && !string.IsNullOrEmpty(errors[0].Field)
            ? new ValidationException($"[{index}].{errors[0].Field}", errors[0].Message)
            : new ValidationException($"[{index}]", string.Join("; ", errors.Select(e => e.Message)));

    private static IDictionary<string, object?> UnwrapOrThrow(WriteResult result, string tableName)
    {
        if (result.Success)
        {
            return result.Data ?? new Dictionary<string, object?>();
        }

        var message = result.Errors.Count == 1
            ? result.Errors[0].Message
            : string.Join("; ", result.Errors.Select(e => e.Message));
        throw new ValidationException($"Write to table '{tableName}' failed: {message}");
    }

    private async Task<TableMetadata> GetTableWithColumnsAsync(
        Guid projectId,
        string tableName,
        CancellationToken cancellationToken)
    {
        var table = await _metadataRepository.GetTableByNameAsync(projectId, tableName, includeColumns: true, cancellationToken);

        if (table is null)
            throw new TableNotFoundException(tableName);

        if (table.Columns.Count == 0)
            throw new InvalidOperationException($"Table '{tableName}' has no columns");

        return table;
    }

    private ColumnMetadata GetPrimaryKeyColumn(TableMetadata table)
    {
        var pkColumn = table.Columns.FirstOrDefault(c => c.IsPrimaryKey)
            ?? table.Columns.FirstOrDefault(c => c.LogicalName == _primaryKeyLogicalName);

        if (pkColumn is null)
            throw new InvalidOperationException($"Table '{table.LogicalName}' has no primary key column");

        return pkColumn;
    }

    /// <summary>
    /// Ensures the project_id is included in the data dictionary.
    /// If not present, adds it; if present, verifies it matches.
    /// </summary>
    private static IDictionary<string, object?> EnsureProjectId(IDictionary<string, object?> data, Guid projectId)
    {
        const string ProjectIdColumn = "project_id";

        if (data.TryGetValue(ProjectIdColumn, out var existingValue))
        {
            // If project_id is already in data, verify it matches
            if (existingValue is Guid existingGuid && existingGuid != projectId)
            {
                throw new ValidationException($"Provided project_id '{existingGuid}' does not match the expected project_id '{projectId}'");
            }
            return data;
        }

        // Create a new dictionary with project_id added
        var result = new Dictionary<string, object?>(data)
        {
            [ProjectIdColumn] = projectId
        };
        return result;
    }

    private static (List<string> Columns, List<string> Parameters, dynamic Values) PrepareInsertParameters(
        IDictionary<string, object?> data,
        IReadOnlyList<ColumnMetadata> columns)
    {
        var columnMap = columns.ToDictionary(c => c.LogicalName, c => c);
        var physicalColumns = new List<string>();
        var parameterNames = new List<string>();
        dynamic values = new ExpandoObject();
        var valuesDict = (IDictionary<string, object?>)values;

        int paramIndex = 0;
        foreach (var (logicalName, value) in data)
        {
            if (!columnMap.TryGetValue(logicalName, out var column))
            {
                throw new ValidationException($"Column '{logicalName}' not found in table metadata");
            }

            physicalColumns.Add(column.PhysicalName);
            var paramName = $"@p{paramIndex}";
            parameterNames.Add(TypeMapper.IsJsonbType(column.DataType) ? $"{paramName}::jsonb" : paramName);

            // Convert value to database type
            var dbValue = DbValueOf(column, value);
            valuesDict[$"p{paramIndex}"] = dbValue;

            paramIndex++;
        }

        return (physicalColumns, parameterNames, values);
    }

    /// <summary>
    /// The value as its column binds it. One that cannot be read as the column's type is the caller's
    /// mistake, refused with the column named -- the conversion's own exception named no column and
    /// answered as a failure of the service.
    /// </summary>
    /// <exception cref="ValidationException">The value cannot be read as the column's type.</exception>
    private static object? DbValueOf(ColumnMetadata column, object? value)
    {
        try
        {
            return TypeMapper.ToDbValue(value, column.DataType);
        }
        catch (Exception e) when (e is FormatException or InvalidOperationException or InvalidCastException or OverflowException)
        {
            throw new ValidationException(
                column.LogicalName,
                $"the column holds {column.DataType.ToString().ToLowerInvariant()} values; the value given cannot be read as one.");
        }
    }

    private static (List<(string ColumnName, string ParameterName)> SetColumns, dynamic Values) PrepareUpdateParameters(
        IDictionary<string, object?> data,
        IReadOnlyList<ColumnMetadata> columns)
    {
        var columnMap = columns.ToDictionary(c => c.LogicalName, c => c);
        var setColumns = new List<(string ColumnName, string ParameterName)>();
        dynamic values = new ExpandoObject();
        var valuesDict = (IDictionary<string, object?>)values;

        int paramIndex = 0;
        foreach (var (logicalName, value) in data)
        {
            if (!columnMap.TryGetValue(logicalName, out var column))
            {
                throw new ValidationException($"Column '{logicalName}' not found in table metadata");
            }

            // Skip primary key columns in SET clause
            if (column.IsPrimaryKey)
                continue;

            var paramName = $"@set{paramIndex}";
            var paramExpr = TypeMapper.IsJsonbType(column.DataType) ? $"{paramName}::jsonb" : paramName;
            setColumns.Add((column.PhysicalName, paramExpr));

            // Convert value to database type
            var dbValue = DbValueOf(column, value);
            valuesDict[$"set{paramIndex}"] = dbValue;

            paramIndex++;
        }

        return (setColumns, values);
    }


    #endregion
}
