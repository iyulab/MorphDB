using System.Text.Json;
using Dapper;
using MorphDB.Core.Exceptions;
using MorphDB.Core.Models;
using MorphDB.Npgsql.Ddl;
using MorphDB.Npgsql.Query;
using Npgsql;

namespace MorphDB.Npgsql.Infrastructure;

/// <summary>
/// The columns a view's stored definition names. PostgreSQL's own view follows a column through a rename, but the
/// definition is kept in logical names and every later change of the view is built from it, so a definition left naming a
/// column under its old name is a view that reads and can no longer be changed. A rename follows the column in every view
/// of the project that reads the table, joined or as its base. A column a view reads cannot be deleted or given another
/// type: PostgreSQL refuses, and the refusal is said in the caller's names.
/// </summary>
/// <remarks>
/// A name is read as <see cref="ViewQueryBuilder"/> reads it: one without a table is a column of the base table, and
/// <c>table.column</c> is a column of the table that name stands for in the view (<see cref="ViewNames"/>) -- a joined
/// table's alias as much as its own name.
/// </remarks>
internal static class ViewColumnReferences
{
    /// <summary>
    /// Every view definition that names <paramref name="from"/> of <paramref name="table"/>, rewritten to name it as
    /// <paramref name="to"/>. Read on the transaction of the rename, before anything is written, so a refusal changes
    /// nothing; the rows are locked, so a view changed at the same moment is read as that change leaves it.
    /// </summary>
    /// <exception cref="SchemaException">
    /// <c>COLUMN_USED_BY_VIEW</c>: a view names the column and cannot name <paramref name="to"/>, or already uses
    /// <paramref name="to"/> for something that is not a column.
    /// </exception>
    public static async Task<List<(Guid ViewId, ViewDefinition Definition)>> PlanRenameAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata table,
        string from,
        string to,
        CancellationToken cancellationToken)
    {
        var rewritten = new List<(Guid ViewId, ViewDefinition Definition)>();
        foreach (var (viewId, name, definition) in await ReadDefinitionsAsync(connection, transaction, table.ProjectId, table.LogicalName, isView: false, cancellationToken))
        {
            if (UsesForSomethingElse(definition, table.LogicalName, to))
            {
                throw new SchemaException(
                    "COLUMN_USED_BY_VIEW",
                    $"Column '{from}' of table '{table.LogicalName}' cannot be renamed to '{to}': view '{name}' already uses that name "
                    + "for something that is not a column. Change the view first, or choose another name.");
            }

            if (!TryRename(definition, table.LogicalName, from, to, out var renamed))
                continue;

            if (to.Contains('.', StringComparison.Ordinal))
            {
                throw new SchemaException(
                    "COLUMN_USED_BY_VIEW",
                    $"Column '{from}' of table '{table.LogicalName}' cannot be renamed to '{to}': view '{name}' names it, and reads what "
                    + "stands before a dot as a table. Change the view first, or choose a name without a dot.");
            }

            rewritten.Add((viewId, renamed));
        }

        return rewritten;
    }

    /// <summary>
    /// The definition of every view of the project that reads the table called <paramref name="name"/> — or, when
    /// <paramref name="isView"/>, the view — joined or as its base. The rows are locked until the transaction ends.
    /// </summary>
    public static async Task<List<(Guid ViewId, string Name, ViewDefinition Definition)>> ReadDefinitionsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid projectId,
        string name,
        bool isView,
        CancellationToken cancellationToken)
    {
        var views = await connection.QueryAsync<(Guid ViewId, string Name, string Definition)>(new CommandDefinition(
            """
            SELECT view_id, logical_name, definition::text
            FROM morphdb._morph_views
            WHERE project_id = @ProjectId AND is_active = true
              AND (definition->>'BaseTable' = @Table
                   OR definition->'Joins' @> jsonb_build_array(jsonb_build_object('Table', @Table::text)))
              AND COALESCE(definition->'Views' @> to_jsonb(@Table::text), false) = @IsView
            ORDER BY view_id
            FOR UPDATE
            """,
            new { ProjectId = projectId, Table = name, IsView = isView },
            transaction,
            cancellationToken: cancellationToken));

        var read = new List<(Guid ViewId, string Name, ViewDefinition Definition)>();
        foreach (var (viewId, reader, json) in views)
        {
            if (JsonSerializer.Deserialize<ViewDefinition>(json) is { } definition)
                read.Add((viewId, reader, definition));
        }

        return read;
    }

    /// <summary>Writes the definitions a rename planned, on the transaction of the rename.</summary>
    public static async Task WriteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IEnumerable<(Guid ViewId, ViewDefinition Definition)> views,
        CancellationToken cancellationToken)
    {
        foreach (var (viewId, definition) in views)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE morphdb._morph_views SET definition = @Definition::jsonb, updated_at = NOW() WHERE view_id = @ViewId",
                new { ViewId = viewId, Definition = JsonSerializer.Serialize(definition) },
                transaction,
                cancellationToken: cancellationToken));

            foreach (var column in definition.Columns.Where(c => !string.IsNullOrEmpty(c.Expression)))
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE morphdb._morph_view_columns SET expression = @Expression WHERE view_id = @ViewId AND logical_name = @Alias",
                    new { ViewId = viewId, column.Alias, column.Expression },
                    transaction,
                    cancellationToken: cancellationToken));
            }
        }
    }

    /// <summary>
    /// The refusal for a column that could not be <paramref name="change"/> because a view reads it, naming the views — or
    /// <c>null</c> when none does. Asked of PostgreSQL's catalog, which refused, rather than of the stored definitions: one an
    /// earlier version left behind a rename names the column by another name.
    /// </summary>
    public static async Task<SchemaException?> RefusalAsync(
        NpgsqlConnection connection,
        TableMetadata table,
        ColumnMetadata column,
        string change,
        CancellationToken cancellationToken)
    {
        var views = await ReadersAsync(connection, table.PhysicalName, column.PhysicalName, cancellationToken);
        return views.Count == 0
            ? null
            : new SchemaException(
                "COLUMN_USED_BY_VIEW",
                $"Column '{column.LogicalName}' of table '{table.LogicalName}' cannot be {change}: it is read by "
                + $"{(views.Count == 1 ? "view" : "views")} {string.Join(", ", views.Select(v => $"'{v}'"))}. "
                + (views.Count == 1 ? "Change or delete the view first." : "Change or delete the views first."));
    }

    /// <summary>
    /// The views PostgreSQL's catalog has reading the table or view <paramref name="relation"/> — or, given one, its
    /// <paramref name="column"/> — by physical name.
    /// </summary>
    public static async Task<List<string>> ReadersAsync(
        NpgsqlConnection connection,
        string relation,
        string? column,
        CancellationToken cancellationToken) =>
        (await connection.QueryAsync<string>(new CommandDefinition(
            """
            SELECT DISTINCT COALESCE(stored.logical_name, reader.relname::text)
            FROM pg_depend dependency
            INNER JOIN pg_rewrite rule
                ON dependency.classid = 'pg_rewrite'::regclass
               AND rule.oid = dependency.objid
            INNER JOIN pg_class reader
                ON reader.oid = rule.ev_class
            LEFT JOIN pg_attribute attribute
                ON attribute.attrelid = dependency.refobjid
               AND attribute.attnum = dependency.refobjsubid
            LEFT JOIN morphdb._morph_views stored
                ON stored.physical_name = reader.relname
               AND stored.is_active = true
            WHERE dependency.refclassid = 'pg_class'::regclass
              AND dependency.refobjid = to_regclass(@Relation)
              AND rule.ev_class <> dependency.refobjid
              AND (@Column::text IS NULL OR attribute.attname = @Column)
            ORDER BY 1
            """,
            new { Relation = DdlBuilder.QuoteIdentifier(relation), Column = column },
            cancellationToken: cancellationToken))).AsList();

    /// <summary>
    /// <paramref name="definition"/> with every reference to the column <paramref name="from"/> of
    /// <paramref name="table"/> naming it as <paramref name="to"/>. Aliases stay, so what a read of the view answers does not
    /// change. False when nothing in the definition names the column.
    /// </summary>
    internal static bool TryRename(ViewDefinition definition, string table, string from, string to, out ViewDefinition renamed)
    {
        var found = false;
        var isBase = definition.BaseTable == table;
        var names = ViewNames.Of(definition);

        string Name(string reference)
        {
            if (names.Names(reference, table, from))
            {
                found = true;
                return $"{reference[..reference.IndexOf('.', StringComparison.Ordinal)]}.{to}";
            }

            if (isBase && reference == from)
            {
                found = true;
                return to;
            }

            return reference;
        }

        string Expression(string text) => SqlIdentifierRewriter.Rewrite(text, token =>
        {
            var qualified = names.Names(token, table, from);
            if (!qualified && !(isBase && token == from))
                return null;

            found = true;
            var column = SqlIdentifierRewriter.Written(to);
            return qualified
                ? $"{SqlIdentifierRewriter.Written(token[..token.IndexOf('.', StringComparison.Ordinal)])}.{column}"
                : column;
        });

        renamed = Rewrite(definition, name => name, Name, Expression);
        return found;
    }

    /// <summary>
    /// <paramref name="definition"/> with each table it reads, each column reference and each expression written as the
    /// functions given say. Aliases stay.
    /// </summary>
    internal static ViewDefinition Rewrite(
        ViewDefinition definition, Func<string, string> table, Func<string, string> reference, Func<string, string> expression) => new()
        {
            BaseTable = table(definition.BaseTable),
            Views = [.. definition.Views.Select(table)],
            Joins = [.. definition.Joins.Select(j => new ViewJoinSpec
            {
                Table = table(j.Table),
                Alias = j.Alias,
                JoinType = j.JoinType,
                Condition = expression(j.Condition),
            })],
            Columns = [.. definition.Columns.Select(c => new ViewColumnSpec
            {
                Source = string.IsNullOrEmpty(c.Source) ? c.Source : reference(c.Source),
                Expression = string.IsNullOrEmpty(c.Expression) ? c.Expression : expression(c.Expression),
                Alias = c.Alias,
                DataType = c.DataType,
                Aggregation = c.Aggregation,
            })],
            Filters = [.. definition.Filters.Select(f => new ViewFilterSpec
            {
                Field = reference(f.Field),
                Operator = f.Operator,
                Value = f.Value,
                LogicalOp = f.LogicalOp,
            })],
            GroupBy = [.. definition.GroupBy.Select(reference)],
            OrderBy = [.. definition.OrderBy.Select(o => new ViewOrderSpec
            {
                Column = reference(o.Column),
                Descending = o.Descending,
                NullOrdering = o.NullOrdering,
            })],
            Limit = definition.Limit,
            Distinct = definition.Distinct,
        };

    /// <summary>
    /// Whether <paramref name="definition"/> uses <paramref name="name"/>, which is no column of <paramref name="table"/> yet,
    /// for something else that would be read as the column once there is one: a function or a keyword in an expression, or
    /// the alias of a computed column the view groups or orders by.
    /// </summary>
    internal static bool UsesForSomethingElse(ViewDefinition definition, string table, string name)
    {
        var isBase = definition.BaseTable == table;
        var names = ViewNames.Of(definition);
        var expressions = definition.Joins.Select(j => j.Condition).Concat(definition.Columns.Select(c => c.Expression).OfType<string>());
        if (expressions.SelectMany(SqlIdentifierRewriter.Identifiers).Any(i => (isBase && i == name) || names.Names(i, table, name)))
            return true;

        return isBase
            && definition.GroupBy.Concat(definition.OrderBy.Select(o => o.Column)).Contains(name, StringComparer.Ordinal)
            && definition.Columns.Any(c => c.Alias == name && (c.Aggregation is not null || string.IsNullOrEmpty(c.Source)));
    }
}
