using Dapper;
using MorphDB.Npgsql.Ddl;
using Npgsql;

namespace MorphDB.Npgsql.Schema;

/// <summary>
/// Gives the deletion a soft-delete table records by marking a row the meaning its relations declare. PostgreSQL acts on
/// a foreign key's <c>ON DELETE</c> when a row is removed, and a marked row is not: without this, a row others still point
/// at is gone for every read while the rows pointing at it stay.
/// </summary>
/// <remarks>
/// <para>A trigger on each soft-delete table, so that every way of deleting meets it - by id, by filter, in a
/// transaction - in the transaction of the delete. It reads the foreign keys from PostgreSQL's catalog: a relation that
/// does not enforce has none, and is left alone as it is when a row is removed.</para>
/// <para>A row that is itself marked points at nothing any more: it neither refuses the delete nor is changed by it. A row
/// that a cascade reaches is deleted as its own table deletes: marked where the table keeps deleted rows, and then its
/// own relations are followed in turn; removed where it does not.</para>
/// <para>The function runs as the role that owns the tables, which no security policy restricts, as PostgreSQL's own
/// referential actions do: a row the caller may not see still holds its parent, and still goes with it.</para>
/// </remarks>
internal static class SoftDeleteReferences
{
    internal const string TriggerName = "trg_morph_marked_references";

    private const string Function = "morphdb.follow_references_of_marked_row()";

    /// <summary>The trigger for one soft-delete table.</summary>
    public static string BuildTrigger(string tablePhysicalName) => TriggerOn(DdlBuilder.QuoteIdentifier(tablePhysicalName));

    private static string TriggerOn(string table) => $"""
        CREATE TRIGGER {TriggerName} AFTER UPDATE ON {table}
        FOR EACH ROW WHEN (OLD."_deleted_at" IS NULL AND NEW."_deleted_at" IS NOT NULL)
        EXECUTE FUNCTION {Function}
        """;

    /// <summary>
    /// Ensures the function, and the trigger on every soft-delete table that has none: one created by a version that did
    /// not follow references. Run at start-up, after the control plane is ensured.
    /// </summary>
    public static async Task EnsureAsync(NpgsqlConnection connection, string owner)
    {
        await connection.ExecuteAsync(FunctionDdl);

        // The owner has to be allowed to create in the schema at the moment the function is handed to it, and only then.
        var role = DdlBuilder.QuoteIdentifier(owner);
        var owned = await connection.ExecuteScalarAsync<bool>(
            "SELECT pg_get_userbyid(proowner) = @Owner FROM pg_proc WHERE oid = to_regprocedure(@Function)",
            new { Owner = owner, Function });
        if (!owned)
        {
            await connection.ExecuteAsync($"""
                BEGIN;
                GRANT USAGE, CREATE ON SCHEMA morphdb TO {role};
                ALTER FUNCTION {Function} OWNER TO {role};
                REVOKE CREATE ON SCHEMA morphdb FROM {role};
                COMMIT;
                """);
        }

        var without = await connection.QueryAsync<string>(
            """
            SELECT rel.oid::regclass::text
            FROM morphdb._morph_tables t
            JOIN pg_class rel ON rel.relname = t.physical_name AND rel.relkind = 'r'
            JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace AND nsp.nspname = current_schema()
            WHERE t.is_active
              AND EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = rel.oid AND a.attname = '_deleted_at' AND NOT a.attisdropped)
              AND NOT EXISTS (SELECT 1 FROM pg_trigger g WHERE g.tgrelid = rel.oid AND g.tgname = @TriggerName)
            """,
            new { TriggerName });
        foreach (var table in without)
        {
            await connection.ExecuteAsync(TriggerOn(table));
        }
    }

    private const string FunctionDdl = $$"""
        CREATE OR REPLACE FUNCTION {{Function}} RETURNS trigger AS $$
        DECLARE
            reference RECORD;
            held BOOLEAN;
            locked BOOLEAN := false;
            unmarked TEXT;
        BEGIN
            -- The relations that refuse come last: a row another relation has just taken along refuses nothing.
            FOR reference IN
                SELECT con.conrelid, con.conrelid::regclass::text AS child, con.confdeltype AS action,
                       source.attname AS source_column, target.attname AS target_column,
                       EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = con.conrelid
                               AND a.attname = '_deleted_at' AND NOT a.attisdropped) AS marks,
                       EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = con.conrelid
                               AND a.attname = '_deleted_by' AND NOT a.attisdropped) AS names_who
                FROM pg_constraint con
                JOIN pg_attribute source ON source.attrelid = con.conrelid AND source.attnum = con.conkey[1]
                JOIN pg_attribute target ON target.attrelid = con.confrelid AND target.attnum = con.confkey[1]
                WHERE con.contype = 'f' AND con.confrelid = TG_RELID AND array_length(con.conkey, 1) = 1
                ORDER BY con.confdeltype IN ('a', 'r'), con.conname
            LOOP
                -- A row being written against this one holds a lock on it that an update passes by and this does not:
                -- it is waited for, and then seen.
                IF NOT locked THEN
                    EXECUTE format('SELECT 1 FROM %s WHERE "_id" = ($1)."_id" FOR UPDATE', TG_RELID::regclass) USING NEW;
                    locked := true;
                END IF;

                unmarked := CASE WHEN reference.marks THEN ' AND c."_deleted_at" IS NULL' ELSE '' END;

                IF reference.action = 'c' AND reference.marks THEN
                    EXECUTE format('UPDATE %s c SET "_deleted_at" = ($1)."_deleted_at"%s WHERE c.%I = ($1).%I%s',
                        reference.child,
                        CASE WHEN reference.names_who AND to_jsonb(NEW) ? '_deleted_by' THEN ', "_deleted_by" = ($1)."_deleted_by"' ELSE '' END,
                        reference.source_column, reference.target_column, unmarked) USING NEW;
                ELSIF reference.action = 'c' THEN
                    EXECUTE format('DELETE FROM %s c WHERE c.%I = ($1).%I',
                        reference.child, reference.source_column, reference.target_column) USING NEW;
                ELSIF reference.action IN ('n', 'd') THEN
                    EXECUTE format('UPDATE %s c SET %I = %s WHERE c.%I = ($1).%I%s',
                        reference.child, reference.source_column,
                        CASE reference.action WHEN 'n' THEN 'NULL' ELSE 'DEFAULT' END,
                        reference.source_column, reference.target_column, unmarked) USING NEW;
                ELSE
                    EXECUTE format('SELECT EXISTS (SELECT 1 FROM %s c WHERE c.%I = ($1).%I%s)',
                        reference.child, reference.source_column, reference.target_column, unmarked) INTO held USING NEW;
                    IF held THEN
                        RAISE EXCEPTION 'a row that is still referenced was deleted' USING ERRCODE = 'restrict_violation';
                    END IF;
                END IF;
            END LOOP;
            RETURN NULL;
        END;
        $$ LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
        """;
}
