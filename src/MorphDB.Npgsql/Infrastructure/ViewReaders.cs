using Dapper;
using MorphDB.Core.Exceptions;
using MorphDB.Npgsql.Ddl;
using MorphDB.Npgsql.Security;
using Npgsql;

namespace MorphDB.Npgsql.Infrastructure;

/// <summary>
/// The views that read a view, while it is given another query. PostgreSQL replaces a view in place only while its columns
/// stay and new ones come last; any other change drops it, which PostgreSQL refuses while a view reads it. So the views
/// above are taken down first, from the top, and put back as they were, from the bottom — unless one of them reads a
/// column that is gone or has another type, which is refused in the caller's names.
/// </summary>
/// <remarks>
/// What reads what is asked of PostgreSQL's catalog, and a view is put back by the catalog's own text of its query, so
/// nothing about the views above is worked out from their declarations.
/// </remarks>
internal static class ViewReaders
{
    // Each relation above the view, with how far above it is: the furthest, so one that reads two of the others is above both.
    private const string Above =
        """
        WITH RECURSIVE above(relation, height) AS (
            SELECT to_regclass(@View)::oid, 0
          UNION
            SELECT rule.ev_class, above.height + 1
            FROM above
            INNER JOIN pg_depend dependency
                ON dependency.classid = 'pg_rewrite'::regclass
               AND dependency.refclassid = 'pg_class'::regclass
               AND dependency.refobjid = above.relation
            INNER JOIN pg_rewrite rule
                ON rule.oid = dependency.objid
               AND rule.ev_class <> above.relation
        )
        """;

    /// <summary>
    /// Gives the view called <paramref name="physicalName"/> the query <paramref name="selectStatement"/>, on the transaction given.
    /// </summary>
    /// <exception cref="SchemaException">
    /// <c>COLUMN_USED_BY_VIEW</c>: a view reads a column the new query does not have, or has with another type.
    /// <c>INVALID_OPERATION</c>: a materialized view above would now read a table with a row-level security policy.
    /// </exception>
    public static async Task ReplaceAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string logicalName,
        string physicalName,
        string selectStatement,
        CancellationToken cancellationToken)
    {
        CommandDefinition Command(string sql) => new(
            sql, new { View = DdlBuilder.QuoteIdentifier(physicalName) }, transaction, cancellationToken: cancellationToken);

        async Task RunAsync(string statement) => await connection.ExecuteAsync(
            new CommandDefinition(statement, transaction: transaction, cancellationToken: cancellationToken));

        const string beforeReplace = "before_replace";
        await transaction.SaveAsync(beforeReplace, cancellationToken);
        try
        {
            await RunAsync(DdlBuilder.BuildCreateOrReplaceView(physicalName, selectStatement));
        }
        catch (PostgresException pg) when (pg.SqlState == PostgresErrorCodes.InvalidTableDefinition)
        {
            await transaction.RollbackAsync(beforeReplace, cancellationToken);

            var read = (await connection.QueryAsync<ReadColumn>(Command(ReadColumns))).AsList();
            var readers = (await connection.QueryAsync<Reader>(Command(
                $"""
                {Above}
                SELECT relation.relname::text AS name,
                       relation.relkind = 'm' AS materialized,
                       pg_get_viewdef(relation.oid) AS query,
                       ARRAY(SELECT pg_get_indexdef(i.indexrelid) FROM pg_index i WHERE i.indrelid = relation.oid) AS indexes
                FROM above
                INNER JOIN pg_class relation ON relation.oid = above.relation
                WHERE above.height > 0
                GROUP BY relation.oid, relation.relname, relation.relkind
                ORDER BY MAX(above.height)
                """))).AsList();

            foreach (var reader in Enumerable.Reverse(readers))
            {
                await RunAsync(reader.Materialized
                    ? DdlBuilder.BuildDropMaterializedView(reader.Name)
                    : DdlBuilder.BuildDropView(reader.Name));
            }

            await RunAsync(DdlBuilder.BuildDropView(physicalName));
            await RunAsync(DdlBuilder.BuildCreateView(physicalName, selectStatement));

            var now = (await connection.QueryAsync<(string Name, string Type)>(Command(
                """
                SELECT attname::text, format_type(atttypid, atttypmod)
                FROM pg_attribute
                WHERE attrelid = to_regclass(@View) AND attnum > 0
                """))).ToDictionary(c => c.Name, c => c.Type, StringComparer.Ordinal);
            if (read.FirstOrDefault(c => !now.TryGetValue(c.Name, out var type) || type != c.Type) is { } lost)
            {
                throw new SchemaException(
                    "COLUMN_USED_BY_VIEW",
                    $"Column '{lost.Name}' of view '{logicalName}' cannot be {(now.ContainsKey(lost.Name) ? "given another type" : "removed or renamed")}: "
                    + $"it is read by {(lost.Readers.Length == 1 ? "view" : "views")} {string.Join(", ", lost.Readers.Select(r => $"'{r}'"))}. "
                    + (lost.Readers.Length == 1 ? "Change or delete that view first." : "Change or delete those views first."));
            }

            foreach (var reader in readers)
            {
                var query = reader.Query.TrimEnd().TrimEnd(';');
                await RunAsync(reader.Materialized
                    ? DdlBuilder.BuildCreateMaterializedView(reader.Name, query, withData: false)
                    : DdlBuilder.BuildCreateView(reader.Name, query));
            }

            await KeepCopiesFromPoliciesAsync(connection, transaction, logicalName, physicalName, cancellationToken);

            foreach (var reader in readers.Where(r => r.Materialized))
            {
                await RunAsync(DdlBuilder.BuildRefreshMaterializedView(reader.Name));
                foreach (var index in reader.Indexes)
                    await RunAsync(index);
            }

            return;
        }

        await KeepCopiesFromPoliciesAsync(connection, transaction, logicalName, physicalName, cancellationToken);
    }

    /// <summary>
    /// A materialized view reads no table with a policy, through a view in between either — and the view in between has just
    /// been given another query.
    /// </summary>
    private static async Task KeepCopiesFromPoliciesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string logicalName, string physicalName, CancellationToken cancellationToken)
    {
        var copies = (await connection.QueryAsync<(string Name, string PhysicalName)>(new CommandDefinition(
            $"""
            {Above}
            SELECT DISTINCT COALESCE(stored.logical_name, relation.relname::text), relation.relname::text
            FROM above
            INNER JOIN pg_class relation ON relation.oid = above.relation AND relation.relkind = 'm'
            LEFT JOIN morphdb._morph_views stored ON stored.physical_name = relation.relname AND stored.is_active = true
            ORDER BY 1
            """,
            new { View = DdlBuilder.QuoteIdentifier(physicalName) },
            transaction,
            cancellationToken: cancellationToken))).AsList();

        foreach (var copy in copies)
        {
            await MaterializedViewPolicyGuard.EnsureReadsNoTableWithPolicyAsync(
                connection, transaction, copy.Name, copy.PhysicalName, $"kept over view '{logicalName}' as changed", cancellationToken);
        }
    }

    // The columns of the view that the views right above it read, and which views those are.
    private const string ReadColumns =
        """
        SELECT attribute.attname::text AS name,
               format_type(attribute.atttypid, attribute.atttypmod) AS type,
               array_agg(DISTINCT COALESCE(stored.logical_name, reader.relname::text)) AS readers
        FROM pg_depend dependency
        INNER JOIN pg_rewrite rule ON rule.oid = dependency.objid
        INNER JOIN pg_class reader ON reader.oid = rule.ev_class
        INNER JOIN pg_attribute attribute
            ON attribute.attrelid = dependency.refobjid AND attribute.attnum = dependency.refobjsubid
        LEFT JOIN morphdb._morph_views stored ON stored.physical_name = reader.relname AND stored.is_active = true
        WHERE dependency.classid = 'pg_rewrite'::regclass
          AND dependency.refclassid = 'pg_class'::regclass
          AND dependency.refobjid = to_regclass(@View)
          AND dependency.refobjsubid > 0
          AND rule.ev_class <> dependency.refobjid
        GROUP BY attribute.attnum, attribute.attname, attribute.atttypid, attribute.atttypmod
        ORDER BY attribute.attnum
        """;

    private sealed class ReadColumn
    {
        public string Name { get; set; } = "";
        public string Type { get; set; } = "";
        public string[] Readers { get; set; } = [];
    }

    private sealed class Reader
    {
        public string Name { get; set; } = "";
        public bool Materialized { get; set; }
        public string Query { get; set; } = "";
        public string[] Indexes { get; set; } = [];
    }
}
