using System.Text.Json;
using Dapper;
using MorphDB.Core.Exceptions;
using MorphDB.Core.Models;
using MorphDB.Npgsql.Ddl;
using MorphDB.Npgsql.Query;
using Npgsql;

namespace MorphDB.Npgsql.Infrastructure;

/// <summary>
/// The tables lookups, rollups and views name, by logical name. A table's rename is followed in every one of the project
/// that names it, as a column's is (<see cref="DerivedColumnReferences"/>, <see cref="ViewColumnReferences"/>): one left
/// with the old name is a lookup whose reads are refused — or, declared to read nothing while its target is missing, reads
/// nothing from a target that is there — and a view that reads and can no longer be changed.
/// </summary>
internal static class TableReferences
{
    /// <summary>
    /// Follows the rename of <paramref name="table"/> — as it is before it, with its columns — to <paramref name="to"/>, on
    /// the transaction of the rename. The caller holds the table's DDL lock, which whoever declares a lookup, a rollup or a
    /// view over the table takes too.
    /// </summary>
    /// <exception cref="SchemaException">
    /// <c>TABLE_USED_BY_VIEW</c>: a view names columns by the table's name and cannot by <paramref name="to"/>, or already
    /// uses <paramref name="to"/> for another of the tables it reads.
    /// </exception>
    public static async Task RenameAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata table,
        string to,
        CancellationToken cancellationToken)
    {
        var views = await PlanViewsAsync(
            connection, transaction, table.ProjectId, table.LogicalName, isView: false,
            table.Columns.Select(c => c.LogicalName).ToHashSet(StringComparer.Ordinal), to, cancellationToken);
        await ViewColumnReferences.WriteAsync(connection, transaction, views, cancellationToken);

        foreach (var config in (string[])["lookup_config", "rollup_config"])
        {
            await connection.ExecuteAsync(new CommandDefinition(
                $"""
                UPDATE morphdb._morph_columns c
                SET {config} = jsonb_set(c.{config}, '{"{targetTable}"}', to_jsonb(@To::text))
                FROM morphdb._morph_tables t
                WHERE t.table_id = c.table_id AND t.project_id = @ProjectId AND t.is_active = true AND c.is_active = true
                  AND c.{config}->>'targetTable' = @From
                """,
                new { table.ProjectId, From = table.LogicalName, To = to },
                transaction,
                cancellationToken: cancellationToken));
        }
    }

    /// <summary>
    /// Follows the rename of <paramref name="view"/> — as it is before it — to <paramref name="to"/> in every view that reads
    /// it, on the transaction of the rename.
    /// </summary>
    /// <exception cref="SchemaException">
    /// <c>VIEW_USED_BY_VIEW</c>: a view names columns by the view's name and cannot by <paramref name="to"/>, or already uses
    /// <paramref name="to"/> for something else it reads.
    /// </exception>
    public static async Task RenameAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        ViewMetadata view,
        string to,
        CancellationToken cancellationToken)
    {
        var views = await PlanViewsAsync(
            connection, transaction, view.ProjectId, view.LogicalName, isView: true,
            view.Columns.Select(c => c.LogicalName).ToHashSet(StringComparer.Ordinal), to, cancellationToken);
        await ViewColumnReferences.WriteAsync(connection, transaction, views, cancellationToken);
    }

    /// <summary>The refusal for a view that could not be deleted because other views read it, naming them.</summary>
    public static async Task<SchemaException> DeleteRefusalAsync(
        NpgsqlConnection connection,
        ViewMetadata view,
        CancellationToken cancellationToken)
    {
        var readers = await ViewColumnReferences.ReadersAsync(connection, view.PhysicalName, column: null, cancellationToken);
        return new SchemaException(
            "VIEW_HAS_DEPENDENTS",
            readers.Count == 0
                ? $"View '{view.LogicalName}' cannot be deleted while other objects depend on it. Delete those first."
                : $"View '{view.LogicalName}' cannot be deleted: it is read by {(readers.Count == 1 ? "view" : "views")} "
                    + $"{string.Join(", ", readers.Select(v => $"'{v}'"))}. "
                    + (readers.Count == 1 ? "Change or delete that view first." : "Change or delete those views first."));
    }

    /// <summary>
    /// The refusal for a table that could not be deleted because PostgreSQL objects depend on it, naming the views that read
    /// it and the relations whose foreign key points at it. The views are asked of PostgreSQL's catalog, which refused.
    /// </summary>
    public static async Task<SchemaException> DeleteRefusalAsync(
        NpgsqlConnection connection,
        TableMetadata table,
        CancellationToken cancellationToken)
    {
        var views = await ViewColumnReferences.ReadersAsync(connection, table.PhysicalName, column: null, cancellationToken);
        var relations = (await connection.QueryAsync<(string Name, string Source)>(new CommandDefinition(
            """
            SELECT r.logical_name, source.logical_name
            FROM morphdb._morph_relations r
            INNER JOIN morphdb._morph_tables source ON source.table_id = r.source_table_id AND source.is_active = true
            WHERE r.is_active = true AND r.enforce_on_write = true AND r.relation_type <> 'ManyToMany'
              AND r.target_table_id = @TableId AND r.source_table_id <> @TableId
            ORDER BY 1, 2
            """,
            new { table.TableId },
            cancellationToken: cancellationToken))).AsList();

        var (reasons, remedies) = (new List<string>(), new List<string>());
        if (views.Count > 0)
        {
            reasons.Add($"it is read by {(views.Count == 1 ? "view" : "views")} {string.Join(", ", views.Select(v => $"'{v}'"))}");
            remedies.Add(views.Count == 1 ? "change or delete the view" : "change or delete the views");
        }

        if (relations.Count > 0)
        {
            reasons.Add(
                $"{(relations.Count == 1 ? "relation" : "relations")} "
                + string.Join(", ", relations.Select(r => $"'{r.Name}' of table '{r.Source}'"))
                + (relations.Count == 1 ? " points at it" : " point at it"));
            remedies.Add(relations.Count == 1 ? "delete the relation" : "delete the relations");
        }

        return new SchemaException(
            "TABLE_HAS_DEPENDENTS",
            reasons.Count == 0
                ? $"Table '{table.LogicalName}' cannot be deleted while other objects depend on it. Delete those first."
                : $"Table '{table.LogicalName}' cannot be deleted: {string.Join(", and ", reasons)}. First {string.Join(" and ", remedies)}.");
    }

    private static async Task<List<(Guid ViewId, ViewDefinition Definition)>> PlanViewsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid projectId,
        string from,
        bool isView,
        IReadOnlySet<string> columns,
        string to,
        CancellationToken cancellationToken)
    {
        SchemaException Refused(string because) => new(
            isView ? "VIEW_USED_BY_VIEW" : "TABLE_USED_BY_VIEW",
            $"{(isView ? "View" : "Table")} '{from}' cannot be renamed to '{to}': view {because}");

        var rewritten = new List<(Guid ViewId, ViewDefinition Definition)>();
        foreach (var (viewId, name, definition) in await ViewColumnReferences.ReadDefinitionsAsync(
            connection, transaction, projectId, from, isView, cancellationToken))
        {
            var names = ViewNames.Of(definition);
            if (Taken(definition, names, from, to, columns))
                throw Refused($"'{name}' reads it and already uses '{to}' for something else. Change the view first, or choose another name.");

            if (to.Contains('.', StringComparison.Ordinal) && !names.IsAlias(from) && Qualifies(definition, from, columns))
            {
                throw Refused(
                    $"'{name}' writes the {(isView ? "view" : "table")}'s name before a column, and reads what stands before the first "
                    + "dot as the table. Change the view first, or choose a name without a dot.");
            }

            rewritten.Add((viewId, Rename(definition, from, to, columns)));
        }

        return rewritten;
    }

    /// <summary>
    /// <paramref name="definition"/> with the table <paramref name="from"/> named as <paramref name="to"/>: as its base, as a
    /// joined table, and before a column. Where a join's alias is the same word, it is the alias that stands before a column,
    /// and it stays. A dotted name in an expression is the table's only when it names one of its
    /// <paramref name="columns"/>, as <see cref="ViewQueryBuilder"/> reads it — it may be a function in a schema otherwise.
    /// </summary>
    internal static ViewDefinition Rename(ViewDefinition definition, string from, string to, IReadOnlySet<string> columns)
    {
        var written = !ViewNames.Of(definition).IsAlias(from);
        string Table(string name) => name == from ? to : name;
        string Name(string reference) => written && Split(reference) is var (table, column) && table == from ? $"{to}.{column}" : reference;
        string Expression(string text) => SqlIdentifierRewriter.Rewrite(text, token =>
            written && Split(token) is var (table, column) && table == from && columns.Contains(column)
                ? $"{SqlIdentifierRewriter.Written(to)}.{SqlIdentifierRewriter.Written(column)}"
                : null);

        return ViewColumnReferences.Rewrite(definition, Table, Name, Expression);
    }

    /// <summary>
    /// Whether <paramref name="to"/> stands for something else in <paramref name="definition"/>: a view beside the table or a
    /// table beside the view — the two may share a name in the project, and not in one definition —, the alias of another
    /// table, the alias of this one where the view also reads it by its name, or what is written before a column.
    /// </summary>
    private static bool Taken(ViewDefinition definition, ViewNames names, string table, string to, IReadOnlySet<string> columns) =>
        definition.BaseTable == to || definition.Joins.Any(j => j.Table == to)
        || (names.IsAlias(to)
            ? names.Tables[to] != table || names.ReadsByItsName(table)
            : Qualifies(definition, to, columns));

    /// <summary>Whether <paramref name="definition"/> writes <paramref name="table"/> before a column.</summary>
    internal static bool Qualifies(ViewDefinition definition, string table, IReadOnlySet<string> columns) =>
        definition.Columns.Select(c => c.Source).OfType<string>()
            .Concat(definition.Filters.Select(f => f.Field))
            .Concat(definition.GroupBy)
            .Concat(definition.OrderBy.Select(o => o.Column))
            .Any(r => Split(r)?.Table == table)
        || definition.Joins.Select(j => j.Condition)
            .Concat(definition.Columns.Select(c => c.Expression).OfType<string>())
            .SelectMany(SqlIdentifierRewriter.Identifiers)
            .Any(i => Split(i) is var (named, column) && named == table && columns.Contains(column));

    /// <summary>A dotted reference as a view reads it: what stands before the first dot is the table.</summary>
    private static (string Table, string Column)? Split(string reference) =>
        reference.Split('.', 2) is [var table, var column] ? (table, column) : null;
}
