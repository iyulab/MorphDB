namespace MorphDB.Core.Exceptions;

/// <summary>
/// Base exception for all MorphDB errors.
/// </summary>
public class MorphDbException : Exception
{
    public string ErrorCode { get; }

    public MorphDbException(string errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    public MorphDbException(string errorCode, string message, Exception innerException)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }
}

/// <summary>
/// Thrown when a schema operation fails.
/// </summary>
public class SchemaException : MorphDbException
{
    public SchemaException(string errorCode, string message)
        : base(errorCode, message) { }

    public SchemaException(string errorCode, string message, Exception innerException)
        : base(errorCode, message, innerException) { }
}

/// <summary>
/// Thrown when a table is not found.
/// </summary>
public class TableNotFoundException : SchemaException
{
    public string TableName { get; }

    public TableNotFoundException(string tableName)
        : base("TABLE_NOT_FOUND", $"Table '{tableName}' not found.")
    {
        TableName = tableName;
    }
}

/// <summary>
/// Thrown when a column is not found.
/// </summary>
public class ColumnNotFoundException : SchemaException
{
    public string TableName { get; }
    public string ColumnName { get; }

    public ColumnNotFoundException(string tableName, string columnName)
        : base("COLUMN_NOT_FOUND", $"Column '{columnName}' not found in table '{tableName}'.")
    {
        TableName = tableName;
        ColumnName = columnName;
    }
}

/// <summary>
/// Thrown when a schema version conflict occurs (optimistic locking).
/// </summary>
public class SchemaVersionConflictException : SchemaException
{
    public int ExpectedVersion { get; }
    public int ActualVersion { get; }

    public SchemaVersionConflictException(int expectedVersion, int actualVersion)
        : base("SCHEMA_VERSION_CONFLICT",
            $"Schema version conflict. Expected {expectedVersion}, but found {actualVersion}.")
    {
        ExpectedVersion = expectedVersion;
        ActualVersion = actualVersion;
    }
}

/// <summary>
/// Thrown when a duplicate name is detected.
/// </summary>
public class DuplicateNameException : SchemaException
{
    public string Name { get; }
    public string EntityType { get; }

    public DuplicateNameException(string entityType, string name)
        : base("DUPLICATE_NAME", $"{entityType} with name '{name}' already exists.")
    {
        EntityType = entityType;
        Name = name;
    }
}

/// <summary>
/// Thrown when a DDL lock cannot be acquired.
/// </summary>
public class LockAcquisitionException : MorphDbException
{
    public string Resource { get; }
    public TimeSpan Timeout { get; }

    public LockAcquisitionException(string resource, TimeSpan timeout)
        : base("LOCK_ACQUISITION_FAILED",
            $"Failed to acquire lock on '{resource}' within {timeout.TotalSeconds} seconds.")
    {
        Resource = resource;
        Timeout = timeout;
    }
}

/// <summary>
/// Thrown when a request does not say which project it applies to.
/// <para>
/// Every schema and data operation is scoped to a project, so this is not an authorization failure —
/// the request is simply incomplete. It exists as a type because the alternative was matching on the
/// text of an <see cref="InvalidOperationException"/>, which made the message part of the contract
/// and let unrelated exceptions carrying the same words fall into the same branch.
/// </para>
/// </summary>
public class MissingProjectException : MorphDbException
{
    public MissingProjectException()
        : base("MISSING_PROJECT", "This request must say which project it applies to. Send an X-Project-Id header.")
    {
    }
}

/// <summary>
/// Thrown when a request addresses a project that does not exist. Exists as a type for the same
/// reason as <see cref="MissingProjectException"/>: the alternative was branching on the
/// <c>ErrorCode</c> string, which made the code literal part of every catch site.
/// <para>
/// The message does not include <see cref="ProjectId"/> — a project id is an internal operating
/// detail this API's own docs say a caller must never forward from an end user, so it does not
/// belong in text a caller may show one. Unlike a table or column name, it names nothing a caller
/// chose; the code and status already say what was wrong, and <see cref="ProjectId"/> is there for
/// a caller (or a log) that needs the id itself.
/// </para>
/// </summary>
public class ProjectNotFoundException : MorphDbException
{
    public Guid ProjectId { get; }

    public ProjectNotFoundException(Guid projectId)
        : base("PROJECT_NOT_FOUND", "Project not found.")
    {
        ProjectId = projectId;
    }
}

/// <summary>
/// Thrown when a request names a project, but the value is not a GUID.
/// <para>
/// Distinct from <see cref="MissingProjectException"/> on purpose: that one says the request said
/// nothing about which project it means, this one says it said something and that something cannot
/// be a project id. Collapsing the two into the same "not present" case sends a caller who mistyped
/// their project id looking for a header they had already sent.
/// </para>
/// </summary>
public class MalformedProjectIdException : MorphDbException
{
    public string Value { get; }

    public MalformedProjectIdException(string value)
        : base("INVALID_PROJECT_ID", $"X-Project-Id must be a GUID; received '{value}'.")
    {
        Value = value;
    }
}

/// <summary>
/// Thrown when a project slug is already in use. A sibling of <see cref="DuplicateNameException"/>
/// with the project-specific code the API documents.
/// </summary>
public class DuplicateSlugException : MorphDbException
{
    public string Slug { get; }

    public DuplicateSlugException(string slug)
        : base("DUPLICATE_SLUG", $"Project slug '{slug}' is already in use.")
    {
        Slug = slug;
    }
}

/// <summary>
/// Thrown when a project is created under an id that is already taken.
/// <para>
/// Only a caller that chooses the id can reach this. It is a conflict rather than a failed insert
/// because a deployment that pins its project id will re-run the same creation request, and the
/// answer it needs is "that one already exists", not an internal error.
/// </para>
/// </summary>
public class DuplicateProjectIdException : MorphDbException
{
    public Guid ProjectId { get; }

    public DuplicateProjectIdException(Guid projectId)
        : base("DUPLICATE_PROJECT_ID", $"Project id '{projectId}' is already in use.")
    {
        ProjectId = projectId;
    }
}

/// <summary>
/// Thrown when a resource is not found.
/// </summary>
public class NotFoundException : MorphDbException
{
    public NotFoundException(string message)
        : base("NOT_FOUND", message)
    {
    }

    public NotFoundException(string resourceType, string identifier)
        : base("NOT_FOUND", $"{resourceType} '{identifier}' not found.")
    {
    }
}

/// <summary>
/// Thrown when a request presents no usable connection secret while authentication is enforced.
/// <para>
/// Distinct from <see cref="MissingProjectException"/> on purpose: that one says the request is
/// incomplete, this one says the caller is not recognized. Collapsing them would tell a caller
/// with a revoked secret to add a header.
/// </para>
/// </summary>
public class UnauthenticatedException : MorphDbException
{
    public UnauthenticatedException()
        : base("UNAUTHENTICATED", "This request presented no valid secret. Send an Authorization: Bearer <secret> header.")
    {
    }
}

/// <summary>
/// Thrown when a recognized secret is not allowed to do what the request asks.
/// </summary>
public class ForbiddenException : MorphDbException
{
    public ForbiddenException(string message)
        : base("FORBIDDEN", message)
    {
    }
}

/// <summary>
/// Thrown when a row cannot be deleted, or its key changed, because rows of another table still
/// reference it through an enforcing relation. The state of the data, not the request, is what has to
/// change first — hence a conflict.
/// </summary>
public class RowReferencedException : MorphDbException
{
    public RowReferencedException(string tableName)
        : base("ROW_REFERENCED",
            $"This row of '{tableName}' is still referenced by rows of another table through a relation. " +
            "Delete or re-point those rows first, or declare the relation with onDelete 'cascade' or 'set-null'.")
    {
        TableName = tableName;
    }

    public string TableName { get; }
}

/// <summary>
/// Thrown when a read meets a row a formula column has no value for — a division by zero, the logarithm of a number
/// that is not positive — and the column is declared to refuse it (<see cref="Models.FormulaUndefined.Fail"/>).
/// </summary>
public class FormulaUndefinedException : MorphDbException
{
    /// <param name="columns">The formula columns of the table that can raise it.</param>
    /// <param name="reason">What kind of operation had no result.</param>
    /// <param name="innerException">What the database raised.</param>
    public FormulaUndefinedException(IReadOnlyList<string> columns, string reason, Exception innerException)
        : base(
            "DATA_EXCEPTION",
            (columns.Count == 1 ? $"The formula column '{columns[0]}'" : $"One of the formula columns {string.Join(", ", columns.Select(c => $"'{c}'"))}")
                + $" has no value for a row this read meets: {reason}. Correct the row, leave the column out of the read, "
                + "or declare the column with \"onUndefined\": \"null\".",
            innerException)
    {
        Columns = columns;
        Reason = reason;
    }

    /// <summary>The formula columns that can have raised it.</summary>
    public IReadOnlyList<string> Columns { get; }

    /// <summary>What kind of operation had no result.</summary>
    public string Reason { get; }
}

/// <summary>
/// Thrown when input validation fails.
/// </summary>
public class ValidationException : MorphDbException
{
    public ValidationException(string message)
        : base("VALIDATION_ERROR", message)
    {
    }

    public ValidationException(string field, string message)
        : base("VALIDATION_ERROR", $"Validation error for '{field}': {message}")
    {
        Field = field;
        Reason = message;
    }

    /// <summary>The field the failure is about, when it names one.</summary>
    public string? Field { get; }

    /// <summary>What is wrong with <see cref="Field"/>, without the field prefix of <see cref="Exception.Message"/>.</summary>
    public string? Reason { get; }
}


/// <summary>
/// Thrown at start-up when the database role MorphDB connects as is a superuser or carries
/// <c>BYPASSRLS</c>. PostgreSQL applies no row-level security to such a role — not even with
/// <c>FORCE ROW LEVEL SECURITY</c> — so every policy declared through MorphDB would be stored and
/// never enforced. A superuser connection also hands the service the power to drop the database.
/// Refusing to start is the only answer that does not fail silently.
/// </summary>
public class InsecureDatabaseRoleException : MorphDbException
{
    public string RoleName { get; }

    public bool IsSuperuser { get; }

    public bool BypassesRowLevelSecurity { get; }

    public InsecureDatabaseRoleException(string roleName, bool isSuperuser, bool bypassesRowLevelSecurity)
        : base(
            "INSECURE_DATABASE_ROLE",
            $"MorphDB connects as role '{roleName}', which is {Describe(isSuperuser, bypassesRowLevelSecurity)}. "
            + "PostgreSQL does not apply row-level security to such a role, so security policies would never be enforced. "
            + "Connect as a role created with NOSUPERUSER NOBYPASSRLS that owns the database "
            + "(see the \"Database role\" section of the README for the SQL, including how to move an existing database to it).")
    {
        RoleName = roleName;
        IsSuperuser = isSuperuser;
        BypassesRowLevelSecurity = bypassesRowLevelSecurity;
    }

    private static string Describe(bool isSuperuser, bool bypassesRowLevelSecurity) =>
        (isSuperuser, bypassesRowLevelSecurity) switch
        {
            (true, true) => "a superuser with BYPASSRLS",
            (true, false) => "a superuser",
            _ => "a role with BYPASSRLS"
        };
}

/// <summary>
/// Thrown at start-up when the role MorphDB logs in as is not a member of the role a caller that
/// bypasses row-level security is switched to. Policies restrict the login role; that other role is
/// how the master secret reaches rows past them. Without the membership every such request would fail
/// on the switch, so the service refuses to start instead of failing those requests one by one.
/// </summary>
public class MissingBypassRoleException : MorphDbException
{
    public string LoginRole { get; }

    public string BypassRole { get; }

    public bool BypassRoleExists { get; }

    public MissingBypassRoleException(string loginRole, string bypassRole, bool bypassRoleExists)
        : base(
            "MISSING_BYPASS_ROLE",
            (bypassRoleExists
                ? $"MorphDB logs in as role '{loginRole}', which is not a member of role '{bypassRole}'. "
                : $"Role '{bypassRole}' does not exist. ")
            + $"A request that bypasses row-level security (the master secret) switches its connection to '{bypassRole}', "
            + "which no policy restricts. Create it and grant it to the login role as a database administrator: "
            + $"CREATE ROLE {bypassRole} NOLOGIN; GRANT {bypassRole} TO {loginRole}; "
            + "(scripts/init.sql and scripts/migrate-to-service-role.sql do both).")
    {
        LoginRole = loginRole;
        BypassRole = bypassRole;
        BypassRoleExists = bypassRoleExists;
    }
}

/// <summary>
/// Thrown at start-up when the role MorphDB logs in as is not a member of the role a caller
/// authenticated by a token is switched to. That role owns no table, so PostgreSQL holds it to
/// row-level security on every table, with or without a policy; it is what closes a table with no
/// policy to a token. Without the membership every such request would fail on the switch, so the
/// service refuses to start instead of failing those requests one by one.
/// </summary>
public class MissingTokenRoleException : MorphDbException
{
    public string LoginRole { get; }

    public string TokenRole { get; }

    public bool TokenRoleExists { get; }

    public MissingTokenRoleException(string loginRole, string tokenRole, bool tokenRoleExists)
        : base(
            "MISSING_TOKEN_ROLE",
            (tokenRoleExists
                ? $"MorphDB logs in as role '{loginRole}', which is not a member of role '{tokenRole}'. "
                : $"Role '{tokenRole}' does not exist. ")
            + $"A request authenticated by a token switches its connection to '{tokenRole}', a role that owns no table and "
            + "so reads a table only as far as a row-level security policy admits it. Create it and grant it to the login "
            + $"role as a database administrator: CREATE ROLE {tokenRole} NOLOGIN; GRANT {tokenRole} TO {loginRole}; "
            + "(scripts/init.sql and scripts/migrate-to-service-role.sql do both).")
    {
        LoginRole = loginRole;
        TokenRole = tokenRole;
        TokenRoleExists = tokenRoleExists;
    }
}
