using Dapper;
using MorphDB.Core.Models;
using Npgsql;

namespace MorphDB.Npgsql.Infrastructure;

/// <summary>
/// The columns an index's stored description names: those it is over, and those its predicate reads. PostgreSQL's own index
/// follows a column through a rename and goes with it when it is dropped; the description is kept beside it and has to do
/// the same, or a table lists an index over a column it does not have, or one that is gone.
/// </summary>
internal static class IndexColumnReferences
{
    /// <summary>
    /// Names <paramref name="column"/> as <paramref name="to"/> — and, when <paramref name="newPhysicalName"/> is given, by
    /// that physical name — in every index of <paramref name="table"/>, on the transaction of the rename.
    /// </summary>
    public static async Task RenameAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata table,
        ColumnMetadata column,
        string to,
        string? newPhysicalName,
        CancellationToken cancellationToken)
    {
        await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE morphdb._morph_indexes
            SET columns = (
                SELECT jsonb_agg(
                    CASE WHEN entry.value->>'column_id' = @ColumnId
                         THEN entry.value || jsonb_build_object(
                             'logical_name', @LogicalName::text,
                             'physical_name', COALESCE(@PhysicalName::text, entry.value->>'physical_name'))
                         ELSE entry.value
                    END ORDER BY entry.ordinality)
                FROM jsonb_array_elements(columns) WITH ORDINALITY entry)
            WHERE table_id = @TableId AND is_active = true
              AND columns @> jsonb_build_array(jsonb_build_object('column_id', @ColumnId::text))
            """,
            new { table.TableId, ColumnId = column.ColumnId.ToString(), LogicalName = to, PhysicalName = newPhysicalName },
            transaction,
            cancellationToken: cancellationToken));

        var predicates = await connection.QueryAsync<(Guid IndexId, string Predicate)>(new CommandDefinition(
            "SELECT index_id, where_clause FROM morphdb._morph_indexes WHERE table_id = @TableId AND is_active = true AND where_clause IS NOT NULL",
            new { table.TableId },
            transaction,
            cancellationToken: cancellationToken));
        foreach (var (indexId, predicate) in predicates)
        {
            var renamed = SqlIdentifierRewriter.Rewrite(
                predicate, token => token == column.LogicalName ? SqlIdentifierRewriter.Written(to) : null);
            if (renamed == predicate)
                continue;

            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE morphdb._morph_indexes SET where_clause = @Predicate WHERE index_id = @IndexId",
                new { IndexId = indexId, Predicate = renamed },
                transaction,
                cancellationToken: cancellationToken));
        }
    }

    /// <summary>
    /// Takes off <paramref name="table"/>'s list every index PostgreSQL no longer has, on the transaction that dropped a
    /// column: the drop takes with it each index over the column and each whose predicate reads it. Returns their names.
    /// </summary>
    public static async Task<IReadOnlyList<string>> ForgetDroppedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata table,
        CancellationToken cancellationToken) =>
        (await connection.QueryAsync<string>(new CommandDefinition(
            """
            UPDATE morphdb._morph_indexes
            SET is_active = false
            WHERE table_id = @TableId AND is_active = true AND to_regclass(quote_ident(physical_name)) IS NULL
            RETURNING logical_name
            """,
            new { table.TableId },
            transaction,
            cancellationToken: cancellationToken))).AsList();
}
