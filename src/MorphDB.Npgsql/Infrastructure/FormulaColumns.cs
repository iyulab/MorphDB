using Dapper;
using MorphDB.Core.Exceptions;
using MorphDB.Core.Formula;
using MorphDB.Core.Models;
using MorphDB.Npgsql.Repositories;
using Npgsql;

namespace MorphDB.Npgsql.Infrastructure;

/// <summary>
/// The columns a formula column names. A formula names the columns of its own row by their logical names, exactly
/// (<see cref="FormulaSql"/>), and every read of a table computes every formula column of it, so a formula left naming
/// a column the table no longer has under that name would leave every read of the table refused. A rename follows the
/// column in every formula of the table, and a delete is refused while a formula names the column.
/// </summary>
internal static class FormulaColumns
{
    /// <summary>
    /// Every formula of <paramref name="table"/> that names <paramref name="from"/>, rewritten to name it as
    /// <paramref name="to"/> (<see cref="FormulaParser.TryRenameColumn"/>): the formula column and its new configuration.
    /// Read on the transaction of the rename, before anything is written, so a refusal changes nothing.
    /// </summary>
    /// <exception cref="SchemaException">
    /// <c>COLUMN_USED_BY_FORMULA</c>: a formula names the column and cannot be rewritten to name the new name.
    /// </exception>
    public static async Task<List<(Guid ColumnId, string Config)>> PlanRenameAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata table,
        string from,
        string to,
        CancellationToken cancellationToken)
    {
        var rewritten = new List<(Guid ColumnId, string Config)>();
        foreach (var (columnId, logicalName, config) in await ReadAsync(connection, transaction, table, cancellationToken))
        {
            if (!FormulaParser.TryRenameColumn(config.Formula, from, to, out var formula))
            {
                throw new SchemaException(
                    "COLUMN_USED_BY_FORMULA",
                    $"Column '{from}' of table '{table.LogicalName}' cannot be renamed to '{to}': the formula column "
                    + $"'{logicalName}' ({config.Formula}) names it and cannot be written to name '{to}'. Change the formula first.");
            }

            if (formula == config.Formula)
                continue;

            rewritten.Add((columnId, MetadataRepository.SerializeConfig(new FormulaColumnConfig
            {
                Formula = formula,
                ReturnType = config.ReturnType,
                Dependencies = [.. config.Dependencies.Select(d => d == from ? to : d)],
                IsVolatile = config.IsVolatile,
                OutputFormat = config.OutputFormat,
            })!));
        }

        return rewritten;
    }

    /// <summary>Writes the configurations <see cref="PlanRenameAsync"/> planned, on the transaction of the rename.</summary>
    public static async Task WriteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IEnumerable<(Guid ColumnId, string Config)> formulas,
        CancellationToken cancellationToken)
    {
        foreach (var (columnId, config) in formulas)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE morphdb._morph_columns SET formula_config = @Config::jsonb WHERE column_id = @ColumnId",
                new { ColumnId = columnId, Config = config },
                transaction,
                cancellationToken: cancellationToken));
        }
    }

    /// <summary>Refuses to delete <paramref name="column"/> while a formula of its table names it; its own formula goes with it.</summary>
    /// <exception cref="SchemaException"><c>COLUMN_USED_BY_FORMULA</c>, naming each formula column and its formula.</exception>
    public static async Task EnsureNoneNamesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata table,
        ColumnMetadata column,
        CancellationToken cancellationToken)
    {
        var naming = (await ReadAsync(connection, transaction, table, cancellationToken))
            .Where(f => f.ColumnId != column.ColumnId)
            .Where(f => new FormulaParser().Parse(f.Config.Formula) is { IsSuccess: true } parsed
                && parsed.ColumnReferences.Contains(column.LogicalName, StringComparer.Ordinal))
            .ToList();
        if (naming.Count == 0)
            return;

        throw new SchemaException(
            "COLUMN_USED_BY_FORMULA",
            $"Column '{column.LogicalName}' of table '{table.LogicalName}' cannot be deleted: "
            + string.Join("; ", naming.Select(f => $"the formula column '{f.LogicalName}' ({f.Config.Formula}) names it"))
            + (naming.Count == 1 ? ". Change or delete that formula column first." : ". Change or delete those formula columns first."));
    }

    private static async Task<List<(Guid ColumnId, string LogicalName, FormulaColumnConfig Config)>> ReadAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata table,
        CancellationToken cancellationToken)
    {
        var rows = await connection.QueryAsync<(Guid ColumnId, string LogicalName, string Config)>(new CommandDefinition(
            """
            SELECT column_id, logical_name, formula_config::text
            FROM morphdb._morph_columns
            WHERE table_id = @TableId AND is_active = true AND formula_config IS NOT NULL AND jsonb_typeof(formula_config) = 'object'
            ORDER BY ordinal_position
            """,
            new { table.TableId },
            transaction,
            cancellationToken: cancellationToken));

        return [.. rows
            .Select(r => (r.ColumnId, r.LogicalName, Config: MetadataRepository.DeserializeConfig<FormulaColumnConfig>(r.Config)))
            .Where(r => r.Config is { Formula: not null })
            .Select(r => (r.ColumnId, r.LogicalName, r.Config!))];
    }
}
