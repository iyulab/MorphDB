using Dapper;
using Microsoft.Extensions.Logging;
using MorphDB.Core.Abstractions;
using MorphDB.Core.Exceptions;
using MorphDB.Npgsql.Ddl;
using MorphDB.Npgsql.Infrastructure;
using MorphDB.Npgsql.Repositories;
using MorphDB.Npgsql.Security;
using Npgsql;

namespace MorphDB.Npgsql.Schema;

/// <summary>
/// PostgreSQL implementation of schema layer management.
/// Handles creation, deletion, and management of project schemas.
/// </summary>
public sealed partial class PostgresSchemaLayerService : ISchemaLayerService
{
    private readonly MorphConnectionFactory _connections;
    private readonly ISchemaNameResolver _schemaNameResolver;
    private readonly IProjectRepository _projectRepository;
    private readonly ILogger<PostgresSchemaLayerService> _logger;

    public PostgresSchemaLayerService(
        MorphConnectionFactory connections,
        ISchemaNameResolver schemaNameResolver,
        IProjectRepository projectRepository,
        ILogger<PostgresSchemaLayerService> logger)
    {
        _connections = connections;
        _schemaNameResolver = schemaNameResolver;
        _projectRepository = projectRepository;
        _logger = logger;
    }

    /// <summary>
    /// The project's recorded schema names. A name computed from the id would be wrong for a project
    /// created under the earlier naming rule, and operating on it would miss — or, for a drop, spare —
    /// the project's real schemas.
    /// </summary>
    private async Task<SchemaNames> RecordedSchemaNamesAsync(Guid projectId, CancellationToken cancellationToken) =>
        await _projectRepository.GetSchemaNamesAsync(projectId, cancellationToken)
        ?? throw new ProjectNotFoundException(projectId);

    /// <inheritdoc/>
    public async Task EnsureGlobalSchemaAsync(CancellationToken cancellationToken = default)
    {
        LogEnsuringGlobalSchema(_logger);

        await using var connection = await _connections.OpenSystemAsync(cancellationToken);

        // Before touching anything: a role PostgreSQL exempts from row-level security would let every
        // later policy be stored and silently ignored. Checked here rather than in the host so an
        // in-process (embedded) caller meets the same refusal as the service.
        await EnsureRoleIsSubjectToRowLevelSecurityAsync(connection);
        await EnsureLoginRoleCanBypassAsync(connection, _connections.BypassRole);
        await EnsureLoginRoleCanActAsTokenAsync(connection, _connections.TokenRole);

        // Repair first: the canonical DDL is IF NOT EXISTS throughout, so it can neither remove nor
        // reshape anything an older version left behind.
        await connection.ExecuteAsync(GlobalSchemaMigrations.BuildPreBootstrapDdl());

        var ddl = DdlBuilder.BuildGlobalSystemSchemaDdl();
        await connection.ExecuteAsync(ddl);
        await connection.ExecuteAsync(GlobalSchemaMigrations.BuildPostBootstrapDdl());
        await SoftDeleteReferences.EnsureAsync(connection, _connections.BypassRole);

        LogGlobalSchemaEnsured(_logger);

        await GrantToCallerRolesAsync(connection, _connections.BypassRole, _connections.TokenRole);
        await MakeViewsReadAsTheirCallerAsync(connection);

        // Last, because it reads the tables just ensured: every stored security policy is projected
        // onto PostgreSQL's own row-level security. A database whose policies were stored by a
        // version that only filtered some reads is enforced by the database from this start on; a
        // database already in step is read and left alone.
        var projector = new NativePolicyProjector(_connections, new MetadataRepository(_connections), _logger);
        await projector.ReconcileAllAsync(cancellationToken);
    }

    /// <summary>
    /// Refuses a connection whose role is a superuser or carries <c>BYPASSRLS</c>. Both attributes
    /// belong to the role itself and are not inherited through membership, so reading them for
    /// <c>current_user</c> is the whole test.
    /// </summary>
    private static async Task EnsureRoleIsSubjectToRowLevelSecurityAsync(NpgsqlConnection connection)
    {
        var role = await connection.QuerySingleAsync<(string Name, bool IsSuperuser, bool BypassesRls)>(
            "SELECT rolname, rolsuper, rolbypassrls FROM pg_roles WHERE rolname = current_user");

        if (role.IsSuperuser || role.BypassesRls)
        {
            throw new InsecureDatabaseRoleException(role.Name, role.IsSuperuser, role.BypassesRls);
        }
    }

    /// <summary>
    /// Refuses a login role that is not a member of <paramref name="bypassRole"/>. A request that
    /// bypasses row-level security switches its connection to that role; without the membership
    /// every such request would fail on the switch.
    /// </summary>
    private static async Task EnsureLoginRoleCanBypassAsync(NpgsqlConnection connection, string bypassRole)
    {
        var state = await connection.QuerySingleAsync<(string Login, bool Exists, bool Member)>(
            """
            SELECT session_user::text,
                   EXISTS (SELECT 1 FROM pg_roles WHERE rolname = @Role),
                   CASE WHEN EXISTS (SELECT 1 FROM pg_roles WHERE rolname = @Role)
                        THEN pg_has_role(session_user, @Role, 'MEMBER') ELSE false END
            """,
            new { Role = bypassRole });

        if (!state.Member)
        {
            throw new MissingBypassRoleException(state.Login, bypassRole, state.Exists);
        }
    }

    /// <summary>
    /// Refuses a login role that is not a member of <paramref name="tokenRole"/>. A request
    /// authenticated by a token switches its connection to that role; without the membership every
    /// such request would fail on the switch.
    /// </summary>
    private static async Task EnsureLoginRoleCanActAsTokenAsync(NpgsqlConnection connection, string tokenRole)
    {
        var state = await connection.QuerySingleAsync<(string Login, bool Exists, bool Member)>(
            """
            SELECT session_user::text,
                   EXISTS (SELECT 1 FROM pg_roles WHERE rolname = @Role),
                   CASE WHEN EXISTS (SELECT 1 FROM pg_roles WHERE rolname = @Role)
                        THEN pg_has_role(session_user, @Role, 'MEMBER') ELSE false END
            """,
            new { Role = tokenRole });

        if (!state.Member)
        {
            throw new MissingTokenRoleException(state.Login, tokenRole, state.Exists);
        }
    }

    /// <summary>
    /// Lets the roles a caller's connection is switched to — the one that bypasses row-level
    /// security and the one a token acts as — read and write what MorphDB keeps: every schema, table,
    /// view and sequence that exists — wherever it lives, <c>public</c> included, where an earlier
    /// version created its data tables — and, through the login role's default privileges, every one
    /// it creates later. A grant is what lets a role reach a table at all; which rows it then finds
    /// is row-level security's to say — every row for the bypass role, which no policy names, and for
    /// the token role what a policy admits. Run on every start; an object already granted is left alone.
    /// </summary>
    /// <remarks>
    /// What MorphDB keeps is what the login role owns and, since data tables are handed to the bypass
    /// role (<see cref="NativePolicyProjector"/>), what that role owns.
    /// </remarks>
    private static async Task GrantToCallerRolesAsync(NpgsqlConnection connection, string bypassRole, string tokenRole)
    {
        var statements = new List<string>();
        foreach (var grantee in new[] { bypassRole, tokenRole })
        {
            var role = DdlBuilder.QuoteIdentifier(grantee);
            var missing = await connection.QueryAsync<(string Kind, string Name)>(
                """
                WITH ours AS (SELECT oid FROM pg_roles WHERE rolname IN (session_user, @Owner))
                SELECT 'schema', quote_ident(n.nspname)
                FROM pg_namespace n
                WHERE n.nspowner IN (SELECT oid FROM ours) AND NOT has_schema_privilege(@Role, n.oid, 'USAGE')
                UNION ALL
                SELECT CASE c.relkind WHEN 'S' THEN 'sequence' WHEN 'm' THEN 'readonly' ELSE 'table' END,
                       format('%I.%I', n.nspname, c.relname)
                FROM pg_class c
                JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE c.relowner IN (SELECT oid FROM ours)
                  AND c.relkind IN ('r', 'p', 'v', 'f', 'm', 'S')
                  AND NOT CASE c.relkind
                      WHEN 'S' THEN has_sequence_privilege(@Role, c.oid, 'USAGE')
                      ELSE has_table_privilege(@Role, c.oid, 'SELECT') END
                """,
                new { Role = grantee, Owner = bypassRole });

            statements.Add($"ALTER DEFAULT PRIVILEGES GRANT USAGE ON SCHEMAS TO {role}");
            statements.Add($"ALTER DEFAULT PRIVILEGES GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO {role}");
            statements.Add($"ALTER DEFAULT PRIVILEGES GRANT USAGE, SELECT, UPDATE ON SEQUENCES TO {role}");
            foreach (var (kind, name) in missing)
            {
                statements.Add(kind switch
                {
                    "schema" => $"GRANT USAGE ON SCHEMA {name} TO {role}",
                    "sequence" => $"GRANT USAGE, SELECT, UPDATE ON SEQUENCE {name} TO {role}",
                    "readonly" => $"GRANT SELECT ON TABLE {name} TO {role}",
                    _ => $"GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE {name} TO {role}",
                });
            }
        }

        // A table belongs to the bypass role, and PostgreSQL lets a role own a table only in a schema
        // it may create in. Granted here, before any request, for the schema new tables are created
        // in: two requests that each create a table would otherwise grant it at the same moment.
        statements.Add(
            $"DO $$ BEGIN IF NOT has_schema_privilege({Literal(bypassRole)}, current_schema(), 'CREATE') THEN " +
            $"EXECUTE format('GRANT CREATE ON SCHEMA %I TO %I', current_schema(), {Literal(bypassRole)}); END IF; END $$");

        await connection.ExecuteAsync(string.Join(";\n", statements));

        static string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
    }

    /// <summary>
    /// Sets <c>security_invoker</c> on every view the login role owns that does not have it — the
    /// views an earlier version created as plain views, which read their tables as their owner and so
    /// held a caller that bypasses row-level security to the policies on the owner. A view already
    /// set is left alone, so a start with nothing to change issues no DDL.
    /// </summary>
    private static async Task MakeViewsReadAsTheirCallerAsync(NpgsqlConnection connection)
    {
        var views = (await connection.QueryAsync<string>(
            """
            SELECT format('%I.%I', n.nspname, c.relname)
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind = 'v'
              AND c.relowner = (SELECT oid FROM pg_roles WHERE rolname = session_user)
              AND NOT coalesce('security_invoker=true' = ANY (c.reloptions), false)
            """)).ToList();

        foreach (var view in views)
        {
            await connection.ExecuteAsync($"ALTER VIEW {view} SET (security_invoker = true)");
        }
    }

    /// <inheritdoc/>
    public async Task<SchemaNames> ProvisionProjectSchemasAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        // Guid.Empty is what a broken mapping yields, not a project. Provisioning it would silently
        // create p_00000000 schemas that every later broken read then collides with — which is
        // exactly how a mis-mapped repository id once surfaced, two steps away from its cause.
        if (projectId == Guid.Empty)
        {
            throw new ArgumentException("Project id must not be empty.", nameof(projectId));
        }

        var schemaNames = await RecordedSchemaNamesAsync(projectId, cancellationToken);

        LogProvisioningSchemas(_logger, projectId, schemaNames.SystemSchema, schemaNames.DataSchema);

        await using var connection = await _connections.OpenSystemAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        try
        {
            // Create system schema
            var createSystemSchemaSql = DdlBuilder.BuildCreateSchema(schemaNames.SystemSchema);
            await connection.ExecuteAsync(createSystemSchemaSql, transaction: transaction);

            // Create data schema
            var createDataSchemaSql = DdlBuilder.BuildCreateSchema(schemaNames.DataSchema);
            await connection.ExecuteAsync(createDataSchemaSql, transaction: transaction);

            // Create system tables in system schema
            var systemTablesSql = DdlBuilder.BuildSystemTablesDdl(schemaNames.SystemSchema);
            await connection.ExecuteAsync(systemTablesSql, transaction: transaction);

            // No extension is enabled here on purpose. Provisioning a project must not require
            // CREATE EXTENSION: managed PostgreSQL gates it behind a server-parameter allow-list,
            // so a project could not be created at all on Azure, Cloud SQL or RDS. Nothing needs it —
            // system tables default to the built-in gen_random_uuid(), and DdlBuilder only accepts
            // function defaults from a fixed set that excludes the uuid-ossp ones.

            await transaction.CommitAsync(cancellationToken);

            LogSchemasProvisioned(_logger, projectId);

            return schemaNames;
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync(cancellationToken);

            LogSchemaProvisioningFailed(_logger, projectId, ex);

            throw;
        }
    }

    /// <inheritdoc/>
    public async Task DropProjectSchemasAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        var schemaNames = await RecordedSchemaNamesAsync(projectId, cancellationToken);

        LogDroppingSchemas(_logger, projectId, schemaNames.SystemSchema, schemaNames.DataSchema);

        await using var connection = await _connections.OpenSystemAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        try
        {
            // Drop data schema first (no dependencies)
            var dropDataSchemaSql = DdlBuilder.BuildDropSchema(schemaNames.DataSchema, cascade: true);
            await connection.ExecuteAsync(dropDataSchemaSql, transaction: transaction);

            // Drop system schema
            var dropSystemSchemaSql = DdlBuilder.BuildDropSchema(schemaNames.SystemSchema, cascade: true);
            await connection.ExecuteAsync(dropSystemSchemaSql, transaction: transaction);

            await transaction.CommitAsync(cancellationToken);

            LogSchemasDropped(_logger, projectId);
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync(cancellationToken);

            LogSchemaDropFailed(_logger, projectId, ex);

            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<bool> SchemaExistsAsync(
        string schemaName,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connections.OpenSystemAsync(cancellationToken);

        var exists = await connection.ExecuteScalarAsync<bool>(
            DdlBuilder.BuildSchemaExistsQuery(),
            new { schemaName });

        return exists;
    }

    /// <inheritdoc/>
    public async Task<SchemaExistenceResult> ProjectSchemasExistAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        var schemaNames = await RecordedSchemaNamesAsync(projectId, cancellationToken);

        var systemExists = await SchemaExistsAsync(schemaNames.SystemSchema, cancellationToken);
        var dataExists = await SchemaExistsAsync(schemaNames.DataSchema, cancellationToken);

        return new SchemaExistenceResult(systemExists, dataExists);
    }

    /// <inheritdoc/>
    public async Task<SchemaStats> GetSchemaStatsAsync(
        string schemaName,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connections.OpenSystemAsync(cancellationToken);

        var result = await connection.QuerySingleOrDefaultAsync<SchemaStatsDto>(
            DdlBuilder.BuildSchemaStatsQuery(),
            new { schemaName });

        if (result is null)
        {
            return new SchemaStats
            {
                SchemaName = schemaName,
                TableCount = 0,
                IndexCount = 0,
                TotalSizeBytes = 0,
                DataSizeBytes = 0,
                IndexSizeBytes = 0
            };
        }

        return new SchemaStats
        {
            SchemaName = schemaName,
            TableCount = result.TableCount,
            IndexCount = result.IndexCount,
            TotalSizeBytes = result.TotalSize,
            DataSizeBytes = result.DataSize,
            IndexSizeBytes = result.IndexSize
        };
    }

    /// <inheritdoc/>
    public async Task<ProjectSchemaStats> GetProjectStatsAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        var schemaNames = await RecordedSchemaNamesAsync(projectId, cancellationToken);

        var systemStats = await GetSchemaStatsAsync(schemaNames.SystemSchema, cancellationToken);
        var dataStats = await GetSchemaStatsAsync(schemaNames.DataSchema, cancellationToken);

        return new ProjectSchemaStats
        {
            ProjectId = projectId,
            SystemSchemaStats = systemStats,
            DataSchemaStats = dataStats
        };
    }

    /// <inheritdoc/>
    public async Task RenameSchemaAsync(
        string oldName,
        string newName,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connections.OpenSystemAsync(cancellationToken);

        var renameSql = DdlBuilder.BuildRenameSchema(oldName, newName);
        await connection.ExecuteAsync(renameSql);

        LogSchemaRenamed(_logger, oldName, newName);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<ManagedSchemaInfo>> ListManagedSchemasAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connections.OpenSystemAsync(cancellationToken);

        const string sql = """
            SELECT
                n.nspname AS schema_name,
                COUNT(DISTINCT c.relname) FILTER (WHERE c.relkind = 'r') AS table_count,
                COALESCE(SUM(pg_total_relation_size(c.oid)) FILTER (WHERE c.relkind = 'r'), 0) AS size_bytes,
                (SELECT min(s.statime) FROM pg_stat_user_tables s WHERE s.schemaname = n.nspname) AS created_at,
                (SELECT p.project_id FROM morphdb._morph_projects p
                 WHERE p.system_schema = n.nspname OR p.data_schema = n.nspname) AS project_id
            FROM pg_namespace n
            LEFT JOIN pg_class c ON c.relnamespace = n.oid
            WHERE n.nspname LIKE 'p_%_sys'
               OR n.nspname LIKE 'p_%_dat'
               OR n.nspname = 'morphdb'
            GROUP BY n.nspname
            ORDER BY n.nspname
            """;

        var results = await connection.QueryAsync<ManagedSchemaDto>(sql);

        return results.Select(r =>
        {
            return new ManagedSchemaInfo
            {
                SchemaName = r.SchemaName,
                SchemaType = _schemaNameResolver.GetSchemaType(r.SchemaName),
                // Read from the project records, not parsed from the name: a name from the earlier
                // eight-digit rule carries only part of the id.
                ProjectId = r.ProjectId,
                TableCount = r.TableCount,
                SizeBytes = r.SizeBytes,
                CreatedAt = r.CreatedAt ?? DateTimeOffset.MinValue
            };
        }).ToList();
    }

    /// <inheritdoc/>
    public async Task<SchemaHealthReport> ValidateSchemaHealthAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        var issues = new List<SchemaHealthIssue>();
        var schemaNames = await RecordedSchemaNamesAsync(projectId, cancellationToken);

        // Check if schemas exist
        var existence = await ProjectSchemasExistAsync(projectId, cancellationToken);

        if (!existence.SystemSchemaExists)
        {
            issues.Add(new SchemaHealthIssue
            {
                Code = "MISSING_SYSTEM_SCHEMA",
                Message = $"System schema '{schemaNames.SystemSchema}' does not exist",
                Severity = SchemaHealthSeverity.Critical,
                AffectedObject = schemaNames.SystemSchema
            });
        }

        if (!existence.DataSchemaExists)
        {
            issues.Add(new SchemaHealthIssue
            {
                Code = "MISSING_DATA_SCHEMA",
                Message = $"Data schema '{schemaNames.DataSchema}' does not exist",
                Severity = SchemaHealthSeverity.Critical,
                AffectedObject = schemaNames.DataSchema
            });
        }

        if (existence.PartiallyExists)
        {
            issues.Add(new SchemaHealthIssue
            {
                Code = "PARTIAL_SCHEMA_STATE",
                Message = "Only one of the two project schemas exists - inconsistent state",
                Severity = SchemaHealthSeverity.Critical
            });
        }

        // If schemas exist, validate system tables
        if (existence.BothExist)
        {
            await ValidateSystemTablesAsync(schemaNames.SystemSchema, issues, cancellationToken);
        }

        return new SchemaHealthReport
        {
            ProjectId = projectId,
            IsHealthy = issues.Count == 0,
            Issues = issues,
            CheckedAt = DateTimeOffset.UtcNow
        };
    }

    private async Task ValidateSystemTablesAsync(
        string systemSchema,
        List<SchemaHealthIssue> issues,
        CancellationToken cancellationToken)
    {
        var requiredTables = new[] { "_tables", "_columns", "_indexes", "_relations", "_schema_changelog" };

        await using var connection = await _connections.OpenSystemAsync(cancellationToken);

        foreach (var tableName in requiredTables)
        {
            var exists = await connection.ExecuteScalarAsync<bool>(
                """
                SELECT EXISTS(
                    SELECT 1 FROM information_schema.tables
                    WHERE table_schema = @schemaName AND table_name = @tableName
                )
                """,
                new { schemaName = systemSchema, tableName });

            if (!exists)
            {
                issues.Add(new SchemaHealthIssue
                {
                    Code = "MISSING_SYSTEM_TABLE",
                    Message = $"Required system table '{tableName}' is missing",
                    Severity = SchemaHealthSeverity.Error,
                    AffectedObject = $"{systemSchema}.{tableName}"
                });
            }
        }
    }

    // DTOs for Dapper mapping
    private sealed class SchemaStatsDto
    {
        public string SchemaName { get; init; } = default!;
        public int TableCount { get; init; }
        public int IndexCount { get; init; }
        public long TotalSize { get; init; }
        public long DataSize { get; init; }
        public long IndexSize { get; init; }
    }

    private sealed class ManagedSchemaDto
    {
        public string SchemaName { get; init; } = default!;
        public int TableCount { get; init; }
        public long SizeBytes { get; init; }
        public DateTimeOffset? CreatedAt { get; init; }
        public Guid? ProjectId { get; init; }
    }

    // LoggerMessage delegates for high-performance logging
    [LoggerMessage(LogLevel.Information, "Ensuring global morphdb schema exists")]
    private static partial void LogEnsuringGlobalSchema(ILogger logger);

    [LoggerMessage(LogLevel.Information, "Global morphdb schema ensured")]
    private static partial void LogGlobalSchemaEnsured(ILogger logger);

    [LoggerMessage(LogLevel.Information, "Provisioning schemas for project {ProjectId}: {SystemSchema}, {DataSchema}")]
    private static partial void LogProvisioningSchemas(ILogger logger, Guid projectId, string systemSchema, string dataSchema);

    [LoggerMessage(LogLevel.Information, "Successfully provisioned schemas for project {ProjectId}")]
    private static partial void LogSchemasProvisioned(ILogger logger, Guid projectId);

    [LoggerMessage(LogLevel.Error, "Failed to provision schemas for project {ProjectId}")]
    private static partial void LogSchemaProvisioningFailed(ILogger logger, Guid projectId, Exception exception);

    [LoggerMessage(LogLevel.Warning, "Dropping schemas for project {ProjectId}: {SystemSchema}, {DataSchema}")]
    private static partial void LogDroppingSchemas(ILogger logger, Guid projectId, string systemSchema, string dataSchema);

    [LoggerMessage(LogLevel.Information, "Successfully dropped schemas for project {ProjectId}")]
    private static partial void LogSchemasDropped(ILogger logger, Guid projectId);

    [LoggerMessage(LogLevel.Error, "Failed to drop schemas for project {ProjectId}")]
    private static partial void LogSchemaDropFailed(ILogger logger, Guid projectId, Exception exception);

    [LoggerMessage(LogLevel.Information, "Renamed schema {OldName} to {NewName}")]
    private static partial void LogSchemaRenamed(ILogger logger, string oldName, string newName);
}
