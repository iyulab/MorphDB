using Dapper;
using MorphDB.Core.Exceptions;
using MorphDB.Core.Models;
using MorphDB.Npgsql.Ddl;
using Npgsql;

namespace MorphDB.Npgsql.Infrastructure;

/// <summary>
/// The relations a column is an end of. A relation is declared on its source column and goes with it, as the column's own
/// CHECK does and as PostgreSQL drops the foreign key. The column it points at is another table's to keep: it is not
/// deleted under the relation. Neither is an end of a many-to-many relation, whose links are rows of a table of their own.
/// </summary>
internal static class RelationColumnReferences
{
    /// <summary>Refuses to delete <paramref name="column"/> while a relation that would not go with it has it as an end.</summary>
    /// <exception cref="SchemaException"><c>COLUMN_USED_BY_RELATION</c>, naming the relations.</exception>
    public static async Task EnsureNonePointsAtAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata table,
        ColumnMetadata column,
        CancellationToken cancellationToken)
    {
        var relations = await PointingAtAsync(connection, transaction, column, cancellationToken);
        if (relations.Count > 0)
            throw Refusal(table, column, "be deleted", relations);
    }

    private static SchemaException Refusal(TableMetadata table, ColumnMetadata column, string change, IReadOnlyList<string> relations) =>
        new("COLUMN_USED_BY_RELATION",
            $"Column '{column.LogicalName}' of table '{table.LogicalName}' cannot {change}: it is an end of "
            + (relations.Count == 1 ? "relation " : "relations ")
            + string.Join(", ", relations.Select(r => $"'{r}'"))
            + (relations.Count == 1 ? ". Delete that relation first." : ". Delete those relations first."));

    private static async Task<IReadOnlyList<string>> PointingAtAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        ColumnMetadata column,
        CancellationToken cancellationToken) =>
        (await connection.QueryAsync<string>(new CommandDefinition(
            """
            SELECT r.logical_name
            FROM morphdb._morph_relations r
            INNER JOIN morphdb._morph_columns source ON source.column_id = r.source_column_id AND source.is_active = true
            WHERE r.is_active = true
              AND ((r.target_column_id = @ColumnId AND r.source_column_id <> @ColumnId)
                   OR (r.source_column_id = @ColumnId AND r.relation_type = 'ManyToMany'))
            ORDER BY r.logical_name
            """,
            new { column.ColumnId },
            transaction,
            cancellationToken: cancellationToken))).AsList();

    /// <summary>
    /// Drops the foreign key that holds <paramref name="relation"/>, if there is one. It is found by its two ends: an earlier
    /// version renamed a physical column and left its constraints named after the old one, and another relation of the same
    /// column may have a foreign key of its own.
    /// </summary>
    public static async Task DropForeignKeysAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata source,
        ColumnMetadata sourceColumn,
        RelationMetadata relation,
        CancellationToken cancellationToken)
    {
        var names = await connection.QueryAsync<string>(new CommandDefinition(
            """
            SELECT con.conname
            FROM pg_constraint con
            INNER JOIN pg_attribute here ON here.attrelid = con.conrelid AND con.conkey = ARRAY[here.attnum]
            INNER JOIN pg_attribute there ON there.attrelid = con.confrelid AND con.confkey = ARRAY[there.attnum]
            INNER JOIN morphdb._morph_tables t ON t.table_id = @TargetTableId
            INNER JOIN morphdb._morph_columns c ON c.column_id = @TargetColumnId
            WHERE con.contype = 'f' AND con.conrelid = to_regclass(quote_ident(@Table)) AND here.attname = @Column
              AND con.confrelid = to_regclass(quote_ident(t.physical_name)) AND there.attname = c.physical_name
            """,
            new { relation.TargetTableId, relation.TargetColumnId, Table = source.PhysicalName, Column = sourceColumn.PhysicalName },
            transaction,
            cancellationToken: cancellationToken));
        foreach (var name in names.AsList())
        {
            await connection.ExecuteAsync(new CommandDefinition(
                DdlBuilder.BuildDropForeignKey(source.PhysicalName, name), transaction: transaction, cancellationToken: cancellationToken));
        }
    }

    /// <summary>
    /// Drops what keeps the values of <paramref name="column"/> unique, found by the column for the reason
    /// <see cref="DropForeignKeysAsync"/> gives; an index the caller declared is not it.
    /// </summary>
    /// <exception cref="SchemaException"><c>COLUMN_USED_BY_RELATION</c>: a foreign key points at the column and needs it unique.</exception>
    public static async Task DropUniqueAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata table,
        ColumnMetadata column,
        CancellationToken cancellationToken)
    {
        var relations = await PointingAtAsync(connection, transaction, column, cancellationToken);
        var names = await connection.QueryAsync<string>(new CommandDefinition(
            """
            SELECT i.relname
            FROM pg_index x
            INNER JOIN pg_class i ON i.oid = x.indexrelid
            INNER JOIN pg_attribute a ON a.attrelid = x.indrelid AND a.attnum = x.indkey[0]
            WHERE x.indrelid = to_regclass(quote_ident(@Table)) AND x.indisunique AND NOT x.indisprimary AND x.indnatts = 1
              AND a.attname = @Column AND starts_with(i.relname, 'uq_')
            """,
            new { Table = table.PhysicalName, Column = column.PhysicalName },
            transaction,
            cancellationToken: cancellationToken));
        foreach (var name in names.AsList())
        {
            try
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    DdlBuilder.BuildDropUniqueConstraint(table.PhysicalName, name), transaction: transaction, cancellationToken: cancellationToken));
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DependentObjectsStillExist && relations.Count > 0)
            {
                throw Refusal(table, column, "stop being unique", relations);
            }
        }
    }

    /// <summary>Deletes the relations declared on a column, on the transaction that dropped it. Returns their names.</summary>
    public static async Task<IReadOnlyList<string>> DeleteDeclaredOnAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        ColumnMetadata column,
        CancellationToken cancellationToken) =>
        (await connection.QueryAsync<string>(new CommandDefinition(
            "UPDATE morphdb._morph_relations SET is_active = false WHERE source_column_id = @ColumnId AND is_active = true RETURNING logical_name",
            new { column.ColumnId },
            transaction,
            cancellationToken: cancellationToken))).AsList();
}
