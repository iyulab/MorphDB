using Dapper;
using MorphDB.Core.Exceptions;
using MorphDB.Core.Models;
using MorphDB.Npgsql.Repositories;
using Npgsql;

namespace MorphDB.Npgsql.Infrastructure;

/// <summary>
/// The columns lookup and rollup columns name: a lookup its own table's <c>relationColumn</c> and its target's columns, a
/// rollup its target's. All are logical names, and a read of a table computes every derived column of it, so one left naming
/// a column its table no longer has under that name leaves every read refused — or, declared to read nothing while the
/// target cannot answer, reads nothing from a target that is there. A rename follows the column in every lookup and rollup
/// of the project. A delete is refused while one needs the column; one declared for a target that may be missing
/// (<see cref="LookupTargetMissing.Null"/>, <see cref="RollupTargetMissing.Empty"/>) does not need its target's.
/// </summary>
internal static class DerivedColumnReferences
{
    /// <summary>
    /// Every lookup and rollup that names <paramref name="from"/> of <paramref name="table"/>, rewritten to name it as
    /// <paramref name="to"/>. Read on the transaction of the rename, before anything is written, so a refusal changes
    /// nothing; the rows are locked, as a rename in the other table it reads may rewrite the same declaration.
    /// </summary>
    /// <exception cref="SchemaException">
    /// <c>COLUMN_USED_BY_LOOKUP</c> or <c>COLUMN_USED_BY_ROLLUP</c>: the declaration cannot name <paramref name="to"/>.
    /// </exception>
    public static async Task<List<(Guid ColumnId, string? Lookup, string? Rollup)>> PlanRenameAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata table,
        string from,
        string to,
        CancellationToken cancellationToken)
    {
        var rewritten = new List<(Guid ColumnId, string? Lookup, string? Rollup)>();
        foreach (var derived in await ReadAsync(connection, transaction, table, cancellationToken))
        {
            if (!derived.OwnNames(table).Concat(derived.TargetNames(table)).Contains(from, StringComparer.Ordinal))
                continue;

            if (!derived.TryRename(table, from, to, out var lookup, out var rollup))
            {
                throw new SchemaException(
                    derived.RefusalCode,
                    $"Column '{from}' of table '{table.LogicalName}' cannot be renamed to '{to}': {derived} names it and cannot "
                    + $"name '{to}'. Choose another name, or delete that column first.");
            }

            rewritten.Add((derived.ColumnId, MetadataRepository.SerializeConfig(lookup), MetadataRepository.SerializeConfig(rollup)));
        }

        return rewritten;
    }

    /// <summary>Writes the declarations <see cref="PlanRenameAsync"/> planned, on the transaction of the rename.</summary>
    public static async Task WriteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IEnumerable<(Guid ColumnId, string? Lookup, string? Rollup)> columns,
        CancellationToken cancellationToken)
    {
        foreach (var (columnId, lookup, rollup) in columns)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE morphdb._morph_columns
                SET lookup_config = COALESCE(@Lookup::jsonb, lookup_config), rollup_config = COALESCE(@Rollup::jsonb, rollup_config)
                WHERE column_id = @ColumnId
                """,
                new { ColumnId = columnId, Lookup = lookup, Rollup = rollup },
                transaction,
                cancellationToken: cancellationToken));
        }
    }

    /// <summary>Refuses to delete <paramref name="column"/> while a lookup or a rollup needs it.</summary>
    /// <exception cref="SchemaException"><c>COLUMN_USED_BY_LOOKUP</c> or <c>COLUMN_USED_BY_ROLLUP</c>, naming the columns.</exception>
    public static async Task EnsureNoneNeedsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata table,
        ColumnMetadata column,
        CancellationToken cancellationToken)
    {
        var needing = (await ReadAsync(connection, transaction, table, cancellationToken))
            .Where(d => d.ColumnId != column.ColumnId)
            .Where(d => (d.TargetMayBeMissing ? d.OwnNames(table) : d.OwnNames(table).Concat(d.TargetNames(table)))
                .Contains(column.LogicalName, StringComparer.Ordinal))
            .ToList();
        if (needing.Count == 0)
            return;

        throw new SchemaException(
            needing[0].RefusalCode,
            $"Column '{column.LogicalName}' of table '{table.LogicalName}' cannot be deleted: "
            + string.Join("; ", needing.Select(d => $"{d} names it"))
            + (needing.Count == 1 ? ". Delete that column first." : ". Delete those columns first."));
    }

    private static async Task<List<Derived>> ReadAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TableMetadata table,
        CancellationToken cancellationToken)
    {
        var rows = await connection.QueryAsync<(Guid ColumnId, Guid TableId, string Name, string TableName, string? Lookup, string? Rollup)>(new CommandDefinition(
            """
            SELECT c.column_id, c.table_id, c.logical_name, t.logical_name, c.lookup_config::text, c.rollup_config::text
            FROM morphdb._morph_columns c
            INNER JOIN morphdb._morph_tables t ON t.table_id = c.table_id AND t.is_active = true
            WHERE t.project_id = @ProjectId AND c.is_active = true
              AND (jsonb_typeof(c.lookup_config) = 'object' OR jsonb_typeof(c.rollup_config) = 'object')
              AND (c.table_id = @TableId OR c.lookup_config->>'targetTable' = @Table OR c.rollup_config->>'targetTable' = @Table)
            ORDER BY c.column_id
            FOR UPDATE OF c
            """,
            new { table.ProjectId, table.TableId, Table = table.LogicalName },
            transaction,
            cancellationToken: cancellationToken));

        return [.. rows.Select(r => new Derived(
            r.ColumnId, r.TableId, r.Name, r.TableName,
            MetadataRepository.DeserializeConfig<LookupColumnConfig>(r.Lookup),
            MetadataRepository.DeserializeConfig<RollupColumnConfig>(r.Rollup)))];
    }

    /// <summary>A lookup or a rollup column, and the columns its declaration names.</summary>
    private sealed record Derived(
        Guid ColumnId, Guid TableId, string Name, string TableName, LookupColumnConfig? Lookup, RollupColumnConfig? Rollup)
    {
        public string RefusalCode => Lookup is not null ? "COLUMN_USED_BY_LOOKUP" : "COLUMN_USED_BY_ROLLUP";

        public bool TargetMayBeMissing =>
            Lookup is { WhenTargetMissing: LookupTargetMissing.Null } || Rollup is { WhenTargetMissing: RollupTargetMissing.Empty };

        /// <summary>The columns of <paramref name="table"/> it names as its own table's.</summary>
        public IEnumerable<string> OwnNames(TableMetadata table) =>
            Lookup is not null && TableId == table.TableId ? [Lookup.RelationColumn] : [];

        /// <summary>The columns of <paramref name="table"/> it names as its target's.</summary>
        public IEnumerable<string> TargetNames(TableMetadata table)
        {
            if (Lookup is not null && Lookup.TargetTable == table.LogicalName)
                return [Lookup.TargetColumn, .. Lookup.MatchColumn is { } match ? [match] : (string[])[], .. DeclaredOrder.Names(Lookup.OrderBy)];
            if (Rollup is not null && Rollup.TargetTable == table.LogicalName)
                return [Rollup.ForeignKeyColumn, Rollup.SourceColumn, .. Rollup.Filter is { } filter ? [filter.Field] : (string[])[], .. DeclaredOrder.Names(Rollup.OrderBy)];
            return [];
        }

        public bool TryRename(TableMetadata table, string from, string to, out LookupColumnConfig? lookup, out RollupColumnConfig? rollup)
        {
            string Own(string name) => TableId == table.TableId && name == from ? to : name;

            (lookup, rollup) = (null, null);
            if (Lookup is not null)
            {
                string Target(string name) => Lookup.TargetTable == table.LogicalName && name == from ? to : name;
                if (!DeclaredOrder.TryRename(Lookup.OrderBy, Target, out var order))
                    return false;

                lookup = new LookupColumnConfig
                {
                    RelationColumn = Own(Lookup.RelationColumn),
                    TargetTable = Lookup.TargetTable,
                    TargetColumn = Target(Lookup.TargetColumn),
                    MatchColumn = Lookup.MatchColumn is null ? null : Target(Lookup.MatchColumn),
                    OrderBy = order,
                    WhenTargetMissing = Lookup.WhenTargetMissing,
                };
            }

            if (Rollup is not null)
            {
                string Target(string name) => Rollup.TargetTable == table.LogicalName && name == from ? to : name;

                // As a rollup's source, `*` is every row rather than a column.
                if (!DeclaredOrder.TryRename(Rollup.OrderBy, Target, out var order) || (Rollup.SourceColumn == from && to == "*"))
                    return false;

                rollup = new RollupColumnConfig
                {
                    Relation = Rollup.Relation,
                    TargetTable = Rollup.TargetTable,
                    ForeignKeyColumn = Target(Rollup.ForeignKeyColumn),
                    SourceColumn = Target(Rollup.SourceColumn),
                    Aggregation = Rollup.Aggregation,
                    Filter = Rollup.Filter is null
                        ? null
                        : new RollupFilter { Field = Target(Rollup.Filter.Field), Operator = Rollup.Filter.Operator, Value = Rollup.Filter.Value },
                    Delimiter = Rollup.Delimiter,
                    OrderBy = order,
                    WhenTargetMissing = Rollup.WhenTargetMissing,
                };
            }

            return true;
        }

        public override string ToString() => $"the {(Lookup is not null ? "lookup" : "rollup")} column '{Name}' of table '{TableName}'";
    }
}
