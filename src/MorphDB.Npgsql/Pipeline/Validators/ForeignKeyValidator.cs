using Dapper;
using MorphDB.Core.Models;
using MorphDB.Core.Pipeline;
using MorphDB.Npgsql.Infrastructure;
using MorphDB.Npgsql.Repositories;
using Npgsql;

namespace MorphDB.Npgsql.Pipeline.Validators;

/// <summary>
/// Checks that referenced records exist in target tables, ahead of the physical FK constraint.
/// This is the layer that answers a caller's mistake with a clean 4xx; the database constraint
/// behind it is what actually holds the invariant under concurrency.
/// </summary>
public sealed class ForeignKeyValidator : IValidator
{
    private readonly MorphConnectionFactory _connections;
    private readonly IMetadataRepository _metadataRepository;

    public ForeignKeyValidator(MorphConnectionFactory connections, IMetadataRepository metadataRepository)
    {
        _connections = connections;
        _metadataRepository = metadataRepository;
    }

    public int Order => PipelineOrder.ForeignKeyValidator;

    // A reference may point at a row an earlier write of the same batch inserted.
    public bool ReadsStoredRows(IWriteContext context) =>
        EnforcedRelations(context.Table).Any(r =>
            context.Table.Columns.FirstOrDefault(c => c.ColumnId == r.SourceColumnId) is { } column
            && context.Data.TryGetValue(column.LogicalName, out var value)
            && value is not null);

    public bool ShouldExecute(IWriteContext context)
    {
        return context.Options.ValidateForeignKeys
            && context.OperationType is WriteOperationType.Insert or WriteOperationType.Update or WriteOperationType.Upsert;
    }

    public async Task ExecuteAsync(IWriteContext context)
    {
        // Get relations where this table is the source (has FK column)
        var relations = EnforcedRelations(context.Table).ToList();

        if (relations.Count == 0)
            return;

        await using var conn = await _connections.LeaseAsync(context.CancellationToken);

        foreach (var relation in relations)
        {
            // Find the source column in this table
            var sourceColumn = context.Table.Columns
                .FirstOrDefault(c => c.ColumnId == relation.SourceColumnId);

            if (sourceColumn is null)
                continue;

            // Skip if the FK field is not in the data or is null
            if (!context.Data.TryGetValue(sourceColumn.LogicalName, out var value) || value is null)
            {
                continue;
            }

            // Get target table metadata
            var targetTable = await _metadataRepository.GetTableByIdAsync(
                relation.TargetTableId,
                includeColumns: true,
                context.CancellationToken);

            if (targetTable is null)
                continue;

            // Find target column
            var targetColumn = targetTable.Columns
                .FirstOrDefault(c => c.ColumnId == relation.TargetColumnId);

            if (targetColumn is null)
                continue;

            // REST binding delivers values as JsonElement, which Dapper binds as jsonb -- and
            // `uuid = jsonb` is not an operator PostgreSQL has, so the reference check threw 42883
            // instead of answering. Every foreign key onto an id column took that path, which meant
            // an enforced relation could not be written through the JSON API at all: the caller got
            // an opaque 500 where a clean rejection (or an accepted write) was due. Converting to
            // the target column's DB value is what the unique validator already does.
            // A value that is not of the column's type is the type check's error; there is nothing to look up for it.
            if (!TypeMapper.TryToDbValue(value, targetColumn.DataType, out var dbValue))
            {
                continue;
            }

            if (dbValue is null)
            {
                // The payload carried a JSON null in a shape the earlier null check did not catch.
                // A null foreign key references nothing, which is allowed.
                continue;
            }

            // Check if referenced record exists
            var exists = await CheckReferenceExistsAsync(
                conn.Connection,
                conn.Transaction,
                targetTable,
                targetColumn,
                dbValue,
                context.CancellationToken);

            if (!exists)
            {
                ((WriteContext)context).AddError(
                    sourceColumn.LogicalName,
                    ValidationErrorCodes.ForeignKeyViolation,
                    $"Referenced record with {targetColumn.LogicalName}='{value}' does not exist in table '{targetTable.LogicalName}'.",
                    value);
            }
        }
    }

    private static IEnumerable<RelationMetadata> EnforcedRelations(TableMetadata table) =>
        table.Relations.Where(r => r.IsActive && r.EnforceOnWrite && r.SourceTableId == table.TableId);

    private static async Task<bool> CheckReferenceExistsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        TableMetadata targetTable,
        ColumnMetadata targetColumn,
        object value,
        CancellationToken cancellationToken)
    {
        var sql = $"SELECT EXISTS(SELECT 1 FROM {targetTable.PhysicalName} WHERE {targetColumn.PhysicalName} = @value";

        // For soft-delete enabled tables, exclude deleted records
        if (targetTable.SoftDeleteEnabled)
        {
            sql += $" AND {SystemColumns.DeletedAt} IS NULL";
        }

        sql += ")";

        return await connection.ExecuteScalarAsync<bool>(
            new CommandDefinition(sql, new { value }, transaction: transaction, cancellationToken: cancellationToken));
    }
}
