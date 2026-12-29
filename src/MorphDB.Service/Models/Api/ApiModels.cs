using System.Text.Json.Serialization;
using MorphDB.Core.Abstractions;
using MorphDB.Core.Exceptions;
using MorphDB.Core.Models;
using MorphDB.Npgsql.Infrastructure;

namespace MorphDB.Service.Models.Api;

#region Common Response Models

/// <summary>
/// Standard API error response.
/// </summary>
public sealed record ErrorResponse
{
    public required string Error { get; init; }
    public string? Message { get; init; }

    /// <summary>
    /// The stable identifier documented in <c>docs/API.md</c>. Required, because that document tells
    /// callers to branch on it: an envelope that leaves it out reads as a code the caller does not
    /// recognise, and their fallback branch runs for an error the API does document.
    /// <c>Error</c> is prose that may be reworded; this is the part that may not.
    /// </summary>
    public required string Code { get; init; }
    public IDictionary<string, string[]>? Details { get; init; }
}

/// <summary>
/// Paginated response wrapper.
/// </summary>
public sealed record PagedResponse<T>
{
    public required IReadOnlyList<T> Data { get; init; }
    public required PaginationInfo Pagination { get; init; }
}

public sealed record PaginationInfo
{
    public int Page { get; init; }
    public int PageSize { get; init; }

    /// <summary>The rows skipped, when the request asked by offset rather than by page; absent otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Offset { get; init; }

    /// <summary>
    /// The rows the list matches, when the request asked for it (<c>count</c>); absent otherwise.
    /// Counting is a second statement over every matching row, so a list counts only when asked — as
    /// PostgREST (<c>Prefer: count=exact</c>) and OData (<c>$count=true</c>) do.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? TotalCount { get; init; }

    /// <summary>The pages <see cref="TotalCount"/> fills; absent when the list was not counted.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TotalPages => TotalCount is { } total && PageSize > 0 ? (int)Math.Ceiling((double)total / PageSize) : null;

    /// <summary>Whether rows follow this page — known without a count, from reading one row past it (<see cref="Probe"/>).</summary>
    public bool HasNext { get; init; }

    public bool HasPrevious => Offset is { } skipped ? skipped > 0 : Page > 1;

    /// <summary>
    /// A page read one row past its size: the page, and whether that extra row was there. A list asks
    /// for <c>pageSize + 1</c> rows so it knows <see cref="HasNext"/> without counting.
    /// </summary>
    public static (List<T> Rows, bool More) Probe<T>(IReadOnlyList<T> rows, int pageSize)
        => rows.Count > pageSize ? ([.. rows.Take(pageSize)], true) : ([.. rows], false);

    /// <summary>
    /// The rows to skip for a request: its offset when it gives one, else the start of its page. An
    /// offset with a page other than 1 is two answers to one question, and is refused.
    /// </summary>
    public static int Skip(int page, int pageSize, int? offset)
    {
        if (offset is null)
        {
            return (page - 1) * pageSize;
        }

        if (offset < 0)
        {
            throw new ValidationException("offset", $"must not be negative, not {offset}.");
        }

        if (page != 1)
        {
            throw new ValidationException("offset", "give either an offset or a page, not both.");
        }

        return offset.Value;
    }

    /// <summary>The page the first returned row falls on, for a request by offset.</summary>
    public static int PageOf(int skipped, int pageSize) => skipped / pageSize + 1;
}

#endregion

#region Schema API Models

/// <summary>
/// Request to create a new table.
/// </summary>
public sealed record CreateTableApiRequest
{
    public required string Name { get; init; }
    public IReadOnlyList<CreateColumnApiRequest> Columns { get; init; } = [];

    /// <summary>
    /// Configuration for system columns. If null, defaults are applied:
    /// - Core columns (_id, _created_at, _updated_at): Always enabled
    /// - Versioning (_version): Enabled by default
    /// - Other columns: Disabled by default
    /// </summary>
    public SystemColumnOptionsApiRequest? SystemColumns { get; init; }

    /// <summary>
    /// The creator's own notes on the table — strings MorphDB stores with it and returns with it, and
    /// never reads (which writer owns it, where it came from). Recorded at creation; a table created
    /// again carries what that creation gives. At most 32 entries, keys 1–128 characters, values up to
    /// 1,024.
    /// </summary>
    public Dictionary<string, string>? Metadata { get; init; }
}

/// <summary>
/// Configuration options for system columns in API requests.
/// </summary>
public sealed record SystemColumnOptionsApiRequest
{
    /// <summary>
    /// Enable _version column for optimistic locking. Default: true.
    /// </summary>
    public bool Versioning { get; init; } = true;

    /// <summary>
    /// Enable _created_by and _updated_by columns. Default: false.
    /// </summary>
    public bool AuditFields { get; init; }

    /// <summary>
    /// Enable _deleted_at and _deleted_by for soft delete. Default: false.
    /// </summary>
    public bool SoftDelete { get; init; }

    /// <summary>
    /// Enable _owner_id for row-level ownership. Default: false.
    /// </summary>
    public bool Ownership { get; init; }

    /// <summary>
    /// Enable _parent_id and _sort_order for hierarchical data. Default: false.
    /// </summary>
    public bool Hierarchy { get; init; }

    /// <summary>
    /// Enable _source_id for external system tracking. Default: false.
    /// </summary>
    public bool SourceTracking { get; init; }

    /// <summary>
    /// Enable _row_state and _row_errors for draft mode and deferred validation. Default: false.
    /// </summary>
    public bool RowState { get; init; }

    /// <summary>
    /// Converts API model to Core SystemColumnOptions.
    /// </summary>
    public SystemColumnOptions ToOptions() => new()
    {
        VersioningEnabled = Versioning,
        AuditFieldsEnabled = AuditFields,
        SoftDeleteEnabled = SoftDelete,
        OwnershipEnabled = Ownership,
        HierarchyEnabled = Hierarchy,
        SourceTrackingEnabled = SourceTracking,
        RowStateEnabled = RowState
    };
}

/// <summary>
/// System column configuration in API responses.
/// </summary>
public sealed record SystemColumnOptionsApiResponse
{
    /// <summary>
    /// Whether timestamps (_created_at, _updated_at) are auto-managed.
    /// </summary>
    public bool Timestamps { get; init; }

    /// <summary>
    /// Whether _version column for optimistic locking is enabled.
    /// </summary>
    public bool Versioning { get; init; }

    /// <summary>
    /// Whether _created_by and _updated_by columns are enabled.
    /// </summary>
    public bool AuditFields { get; init; }

    /// <summary>
    /// Whether _deleted_at and _deleted_by for soft delete are enabled.
    /// </summary>
    public bool SoftDelete { get; init; }

    /// <summary>
    /// Whether _owner_id for row-level ownership is enabled.
    /// </summary>
    public bool Ownership { get; init; }

    /// <summary>
    /// Whether _parent_id and _sort_order for hierarchical data are enabled.
    /// </summary>
    public bool Hierarchy { get; init; }

    /// <summary>
    /// Whether _source_id for external system tracking is enabled.
    /// </summary>
    public bool SourceTracking { get; init; }

    /// <summary>
    /// Whether _row_state and _row_errors for draft mode are enabled.
    /// </summary>
    public bool RowState { get; init; }

    /// <summary>
    /// Creates response from TableMetadata.
    /// </summary>
    public static SystemColumnOptionsApiResponse FromMetadata(TableMetadata table) => new()
    {
        Timestamps = table.TimestampsEnabled,
        Versioning = table.VersioningEnabled,
        AuditFields = table.AuditFieldsEnabled,
        SoftDelete = table.SoftDeleteEnabled,
        Ownership = table.OwnershipEnabled,
        Hierarchy = table.HierarchyEnabled,
        SourceTracking = table.SourceTrackingEnabled,
        RowState = table.RowStateEnabled
    };
}

/// <summary>
/// Request to create a column.
/// </summary>
public sealed record CreateColumnApiRequest
{
    public required string Name { get; init; }
    public required string Type { get; init; }
    public bool Nullable { get; init; } = true;
    public bool Unique { get; init; }
    public bool Indexed { get; init; }
    public string? Default { get; init; }

    /// <summary>
    /// CHECK constraint expression (e.g. "price > 0 AND price &lt; 10000").
    /// </summary>
    public string? Check { get; init; }

    /// <summary>
    /// Configuration for lookup fields that reference related table data.
    /// When set, creates a virtual lookup column instead of a physical column.
    /// </summary>
    public LookupConfigApiRequest? Lookup { get; init; }

    /// <summary>
    /// Configuration for rollup fields that aggregate data from related tables.
    /// When set, creates a virtual rollup column instead of a physical column.
    /// </summary>
    public RollupConfigApiRequest? Rollup { get; init; }

    /// <summary>
    /// Configuration for formula fields that compute values from expressions.
    /// When set, creates a virtual formula column instead of a physical column.
    /// </summary>
    public FormulaConfigApiRequest? Formula { get; init; }
}

/// <summary>
/// Request to update a table.
/// </summary>
public sealed record UpdateTableApiRequest
{
    public string? Name { get; init; }

    /// <summary>
    /// The schema version the caller last read. Required: a request that omits it is refused at
    /// binding (<c>400 INVALID_ARGUMENT</c>) rather than compared as version 0, which answered every
    /// omission with a <c>409 SCHEMA_VERSION_CONFLICT</c> that meant something else.
    /// </summary>
    public required int Version { get; init; }
}

/// <summary>
/// Request to add a column to existing table.
/// </summary>
public sealed record AddColumnApiRequest
{
    public required string Name { get; init; }
    public required string Type { get; init; }
    public bool Nullable { get; init; } = true;
    public bool Unique { get; init; }
    public bool Indexed { get; init; }
    public string? Default { get; init; }

    /// <summary>
    /// CHECK constraint expression (e.g. "quantity >= 0 AND quantity &lt;= 10000").
    /// </summary>
    public string? Check { get; init; }

    /// <summary>
    /// Configuration for lookup fields that reference related table data.
    /// When set, creates a virtual lookup column instead of a physical column.
    /// </summary>
    public LookupConfigApiRequest? Lookup { get; init; }

    /// <summary>
    /// Configuration for rollup fields that aggregate data from related tables.
    /// When set, creates a virtual rollup column instead of a physical column.
    /// </summary>
    public RollupConfigApiRequest? Rollup { get; init; }

    /// <summary>
    /// Configuration for formula fields that compute values from expressions.
    /// When set, creates a virtual formula column instead of a physical column.
    /// </summary>
    public FormulaConfigApiRequest? Formula { get; init; }
}

/// <summary>
/// Configuration for lookup fields in API requests.
/// </summary>
public sealed record LookupConfigApiRequest
{
    /// <summary>
    /// The relation column in this table (foreign key column name).
    /// </summary>
    public required string RelationColumn { get; init; }

    /// <summary>
    /// The target table to look up from.
    /// </summary>
    public required string TargetTable { get; init; }

    /// <summary>
    /// The column to retrieve from the target table.
    /// </summary>
    public required string TargetColumn { get; init; }

    /// <summary>
    /// The target column the relation column's value is matched against. Default: the target
    /// column of the relation declared on the relation column, else the target's <c>_id</c>.
    /// </summary>
    public string? MatchColumn { get; init; }

    /// <summary>
    /// When several target rows match, the one read is the first in this order —
    /// comma-separated <c>column [asc|desc]</c> terms over the target. Default: <c>_id asc</c>.
    /// </summary>
    public string? OrderBy { get; init; }

    /// <summary>
    /// What a read does while the target cannot answer the declaration — the table absent, or
    /// without the read, matched or ordering column: <c>fail</c> (default — the lookup is refused when
    /// declared and fails reads, naming what is missing) or <c>null</c> (the lookup reads null until
    /// the target answers). A relation column this table lacks, or an order that is not a column
    /// list, is refused either way.
    /// </summary>
    public string? WhenTargetMissing { get; init; }

    public LookupColumnConfig ToModel() => new()
    {
        RelationColumn = RelationColumn,
        TargetTable = TargetTable,
        TargetColumn = TargetColumn,
        MatchColumn = MatchColumn,
        OrderBy = OrderBy,
        WhenTargetMissing = ParseWhenTargetMissing(WhenTargetMissing)
    };

    private static LookupTargetMissing ParseWhenTargetMissing(string? value) => value?.ToLowerInvariant() switch
    {
        null or "fail" => LookupTargetMissing.Fail,
        "null" => LookupTargetMissing.Null,
        _ => throw new ArgumentException($"Unknown whenTargetMissing '{value}'. Supported: fail, null.")
    };
}

public sealed record RollupConfigApiRequest
{
    /// <summary>
    /// The relation that connects to the records to roll up.
    /// </summary>
    public required string Relation { get; init; }

    /// <summary>
    /// The table containing the records to roll up (child table).
    /// </summary>
    public required string TargetTable { get; init; }

    /// <summary>
    /// The foreign key column in the target table that references this table.
    /// </summary>
    public required string ForeignKeyColumn { get; init; }

    /// <summary>
    /// The column in the target table to aggregate.
    /// Use "*" for COUNT operations.
    /// </summary>
    public string SourceColumn { get; init; } = "*";

    /// <summary>
    /// The aggregation function: count, count-values, count-empty, sum, average, min, max,
    /// string-concat, array-values, percent-checked, percent-unchecked,
    /// earliest-date, latest-date, date-range, all-true, any-true.
    /// </summary>
    public required string Aggregation { get; init; }

    /// <summary>
    /// Optional filter to apply before aggregation.
    /// </summary>
    public RollupFilterApiRequest? Filter { get; init; }

    /// <summary>
    /// Delimiter for string-concat aggregation. Default: ", ".
    /// </summary>
    public string? Delimiter { get; init; }

    /// <summary>
    /// Order by expression for string-concat and array-values aggregations.
    /// </summary>
    public string? OrderBy { get; init; }

    /// <summary>
    /// What a read does while the target cannot answer the declaration — the table absent, or
    /// without a column the rollup names: <c>fail</c> (default — the rollup is refused when declared
    /// and fails reads, naming what is missing) or <c>empty</c> (it reads what a row no target row
    /// points at reads, until the target answers).
    /// </summary>
    public string? WhenTargetMissing { get; init; }

    /// <summary>
    /// Converts to core RollupColumnConfig model.
    /// </summary>
    public RollupColumnConfig ToModel() => new()
    {
        Relation = Relation,
        TargetTable = TargetTable,
        ForeignKeyColumn = ForeignKeyColumn,
        SourceColumn = SourceColumn,
        Aggregation = ParseRollupAggregation(Aggregation),
        Filter = Filter?.ToModel(),
        Delimiter = Delimiter,
        OrderBy = OrderBy,
        WhenTargetMissing = WhenTargetMissing?.ToLowerInvariant() switch
        {
            null or "fail" => RollupTargetMissing.Fail,
            "empty" => RollupTargetMissing.Empty,
            _ => throw new ArgumentException($"Unknown whenTargetMissing '{WhenTargetMissing}'. Supported: fail, empty.")
        }
    };

    private static RollupAggregation ParseRollupAggregation(string aggregation)
    {
        return aggregation.ToLowerInvariant().Replace("-", "").Replace("_", "") switch
        {
            "count" => RollupAggregation.Count,
            "countvalues" => RollupAggregation.CountValues,
            "countempty" => RollupAggregation.CountEmpty,
            "sum" => RollupAggregation.Sum,
            "average" or "avg" => RollupAggregation.Average,
            "min" => RollupAggregation.Min,
            "max" => RollupAggregation.Max,
            "stringconcat" or "concat" => RollupAggregation.StringConcat,
            "arrayvalues" or "array" => RollupAggregation.ArrayValues,
            "percentchecked" => RollupAggregation.PercentChecked,
            "percentunchecked" => RollupAggregation.PercentUnchecked,
            "earliestdate" or "earliest" => RollupAggregation.EarliestDate,
            "latestdate" or "latest" => RollupAggregation.LatestDate,
            "daterange" => RollupAggregation.DateRange,
            "alltrue" or "all" => RollupAggregation.AllTrue,
            "anytrue" or "any" => RollupAggregation.AnyTrue,
            _ => throw new ArgumentException(
                $"Unknown rollup aggregation '{aggregation}'. Supported: count, count-values, count-empty, sum, " +
                "average, min, max, string-concat, array-values, percent-checked, percent-unchecked, " +
                "earliest-date, latest-date, date-range, all-true, any-true.")
        };
    }
}

/// <summary>
/// Filter configuration for rollup operations in API requests.
/// </summary>
public sealed record RollupFilterApiRequest
{
    /// <summary>
    /// The field to filter on.
    /// </summary>
    public required string Field { get; init; }

    /// <summary>
    /// The comparison operator: eq, neq, gt, gte, lt, lte, like, ilike, contains, startswith, endswith, isnull, isnotnull.
    /// </summary>
    public required string Operator { get; init; }

    /// <summary>
    /// The value to compare against.
    /// </summary>
    public object? Value { get; init; }

    /// <summary>
    /// Converts to core RollupFilter model.
    /// </summary>
    public RollupFilter ToModel() => new()
    {
        Field = Field,
        Operator = ApiModelExtensions.ParseFilterOperator(Operator),
        Value = Value
    };
}

/// <summary>
/// Configuration for formula fields in API requests.
/// </summary>
public sealed record FormulaConfigApiRequest
{
    /// <summary>
    /// The formula expression in MorphDB formula syntax.
    /// Supports column references like {field_name}, operators (+, -, *, /),
    /// and functions (IF, CONCAT, UPPER, LOWER, NOW, etc.).
    /// </summary>
    public required string Formula { get; init; }

    /// <summary>
    /// Optional explicit return type. If not specified, type is inferred from the formula.
    /// </summary>
    public string? ReturnType { get; init; }

    /// <summary>
    /// What a row reads when an operation of the formula has no result for it (a division by zero, the logarithm of a
    /// number that is not positive): <c>fail</c>, the default, refuses the read; <c>null</c> leaves the value empty.
    /// </summary>
    public string? OnUndefined { get; init; }

    /// <summary>
    /// Format string for output (e.g., currency, percentage).
    /// </summary>
    public string? OutputFormat { get; init; }

    /// <summary>
    /// Converts to core FormulaColumnConfig model.
    /// </summary>
    public FormulaColumnConfig ToModel() => new()
    {
        Formula = Formula,
        ReturnType = ReturnType != null ? ApiModelExtensions.ParseDataType(ReturnType) : MorphDataType.Text,
        OnUndefined = OnUndefined?.ToLowerInvariant() switch
        {
            null or "fail" => FormulaUndefined.Fail,
            "null" => FormulaUndefined.Null,
            _ => throw new ArgumentException($"Unknown value '{OnUndefined}' for 'onUndefined'. Supported values: fail, null."),
        },
        OutputFormat = OutputFormat
    };
}

/// <summary>
/// Request to update a column.
/// </summary>
public sealed record UpdateColumnApiRequest
{
    public string? Name { get; init; }
    public string? Default { get; init; }
    public string? Type { get; init; }
    public bool? Nullable { get; init; }
    public bool? Unique { get; init; }
    public string? Check { get; init; }

    /// <summary>
    /// The schema version the caller last read. Required — see <see cref="UpdateTableApiRequest.Version"/>.
    /// </summary>
    public required int Version { get; init; }

    /// <summary>
    /// When true, forces type conversion even if it may cause data loss.
    /// PostgreSQL will attempt CAST using the USING clause.
    /// </summary>
    public bool ForceCast { get; init; }
}

/// <summary>
/// Request to create an index.
/// </summary>
public sealed record CreateIndexApiRequest
{
    public required string Name { get; init; }
    public required IReadOnlyList<string> Columns { get; init; }
    public string Type { get; init; } = "btree";
    public bool Unique { get; init; }
    public string? Where { get; init; }
}

/// <summary>
/// Request to create a relation.
/// </summary>
public sealed record CreateRelationApiRequest
{
    public required string Name { get; init; }
    public required string SourceTable { get; init; }
    public required string SourceColumn { get; init; }
    public required string TargetTable { get; init; }
    public required string TargetColumn { get; init; }
    public string Type { get; init; } = "one-to-many";
    public string OnDelete { get; init; } = "no-action";

    /// <summary>
    /// Whether writes are validated against this relation. Omit it to take the project's
    /// <c>defaultEnforceOnWrite</c>, which is true unless the project says otherwise.
    /// Set false to declare the link without gating writes on it — joins and navigation still see
    /// it. Needed by callers that rebuild tables wholesale, where a child can legitimately be
    /// written before its parent has been reloaded.
    /// </summary>
    public bool? EnforceOnWrite { get; init; }

    /// <summary>
    /// Whether cascade behaviour is handled by the application layer. Defaults to true.
    /// </summary>
    public bool VirtualCascade { get; init; } = true;
}

/// <summary>
/// Table API response.
/// </summary>
public sealed record TableApiResponse
{
    public Guid Id { get; init; }
    public required string Name { get; init; }
    public int Version { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public IReadOnlyList<ColumnApiResponse> Columns { get; init; } = [];
    public IReadOnlyList<IndexApiResponse> Indexes { get; init; } = [];
    public IReadOnlyList<RelationApiResponse> Relations { get; init; } = [];

    /// <summary>
    /// System column configuration for this table.
    /// </summary>
    public SystemColumnOptionsApiResponse SystemColumns { get; init; } = new();

    /// <summary>
    /// The creator's notes recorded when the table was created; empty when none were given.
    /// </summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();

    public static TableApiResponse FromMetadata(TableMetadata table) => new()
    {
        Metadata = table.Metadata,
        Id = table.TableId,
        Name = table.LogicalName,
        Version = table.SchemaVersion,
        CreatedAt = table.CreatedAt,
        UpdatedAt = table.UpdatedAt,
        // project_id is an internal operating detail — the request is already project-scoped, so
        // the column says nothing to a consumer and stays out of the schema surface (§3.10-B2).
        Columns = table.ExposedColumns().Select(ColumnApiResponse.FromMetadata).ToList(),
        Indexes = table.Indexes.Select(IndexApiResponse.FromMetadata).ToList(),
        Relations = table.Relations.Select(RelationApiResponse.FromMetadata).ToList(),
        SystemColumns = SystemColumnOptionsApiResponse.FromMetadata(table)
    };
}

/// <summary>
/// Column API response.
/// </summary>
public sealed record ColumnApiResponse
{
    public Guid Id { get; init; }
    public required string Name { get; init; }
    public required string Type { get; init; }
    public bool Nullable { get; init; }
    public bool Unique { get; init; }
    public bool PrimaryKey { get; init; }
    public bool Indexed { get; init; }
    public string? Default { get; init; }
    public string? Check { get; init; }
    public int Position { get; init; }

    /// <summary>
    /// Whether this is a derived/virtual column (lookup, rollup, formula).
    /// </summary>
    public bool IsDerived { get; init; }

    /// <summary>
    /// Lookup configuration if this is a lookup column.
    /// </summary>
    public LookupConfigApiResponse? Lookup { get; init; }

    /// <summary>
    /// Rollup configuration if this is a rollup column.
    /// </summary>
    public RollupConfigApiResponse? Rollup { get; init; }

    /// <summary>
    /// Formula configuration if this is a formula column.
    /// </summary>
    public FormulaConfigApiResponse? Formula { get; init; }

    public static ColumnApiResponse FromMetadata(ColumnMetadata column) => new()
    {
        Id = column.ColumnId,
        Name = column.LogicalName,
        Type = column.DataType.ToString().ToLowerInvariant(),
        Nullable = column.IsNullable,
        Unique = column.IsUnique,
        PrimaryKey = column.IsPrimaryKey,
        Indexed = column.IsIndexed,
        Default = column.DefaultValue,
        Check = column.CheckExpression,
        Position = column.OrdinalPosition,
        IsDerived = column.IsDerived,
        Lookup = column.LookupConfig != null
            ? LookupConfigApiResponse.FromModel(column.LookupConfig)
            : null,
        Rollup = column.RollupConfig != null
            ? RollupConfigApiResponse.FromModel(column.RollupConfig)
            : null,
        Formula = column.FormulaConfig != null
            ? FormulaConfigApiResponse.FromModel(column.FormulaConfig)
            : null
    };
}

/// <summary>
/// Lookup configuration in API responses.
/// </summary>
public sealed record LookupConfigApiResponse
{
    /// <summary>
    /// The relation column in this table (foreign key column name).
    /// </summary>
    public required string RelationColumn { get; init; }

    /// <summary>
    /// The target table to look up from.
    /// </summary>
    public required string TargetTable { get; init; }

    /// <summary>
    /// The column to retrieve from the target table.
    /// </summary>
    public required string TargetColumn { get; init; }

    /// <summary>
    /// The target column matched against (as declared; null for the default).
    /// </summary>
    public string? MatchColumn { get; init; }

    /// <summary>
    /// The order choosing among several matches (as declared; null for the default).
    /// </summary>
    public string? OrderBy { get; init; }

    /// <summary>
    /// What a read does while the target cannot answer the declaration: <c>fail</c> or <c>null</c>.
    /// </summary>
    public required string WhenTargetMissing { get; init; }

    public static LookupConfigApiResponse FromModel(LookupColumnConfig config) => new()
    {
        RelationColumn = config.RelationColumn,
        TargetTable = config.TargetTable,
        TargetColumn = config.TargetColumn,
        MatchColumn = config.MatchColumn,
        OrderBy = config.OrderBy,
        WhenTargetMissing = config.WhenTargetMissing == LookupTargetMissing.Null ? "null" : "fail"
    };
}

/// <summary>
/// Rollup configuration in API responses.
/// </summary>
public sealed record RollupConfigApiResponse
{
    /// <summary>
    /// The relation that connects to the records to roll up.
    /// </summary>
    public required string Relation { get; init; }

    /// <summary>
    /// The target table containing the records to roll up.
    /// </summary>
    public required string TargetTable { get; init; }

    /// <summary>
    /// The foreign key column in the target table.
    /// </summary>
    public required string ForeignKeyColumn { get; init; }

    /// <summary>
    /// The column being aggregated.
    /// </summary>
    public required string SourceColumn { get; init; }

    /// <summary>
    /// The aggregation function being applied.
    /// </summary>
    public required string Aggregation { get; init; }

    /// <summary>
    /// Optional filter applied before aggregation.
    /// </summary>
    public RollupFilterApiResponse? Filter { get; init; }

    /// <summary>
    /// Delimiter for string concatenation.
    /// </summary>
    public string? Delimiter { get; init; }

    /// <summary>
    /// Order by expression for ordered aggregations.
    /// </summary>
    public string? OrderBy { get; init; }

    /// <summary>
    /// What a read does while the target cannot answer: <c>fail</c> or <c>empty</c>.
    /// </summary>
    public required string WhenTargetMissing { get; init; }

    public static RollupConfigApiResponse FromModel(RollupColumnConfig config) => new()
    {
        WhenTargetMissing = config.WhenTargetMissing == RollupTargetMissing.Empty ? "empty" : "fail",
        Relation = config.Relation,
        TargetTable = config.TargetTable,
        ForeignKeyColumn = config.ForeignKeyColumn,
        SourceColumn = config.SourceColumn,
        Aggregation = FormatAggregation(config.Aggregation),
        Filter = config.Filter != null ? RollupFilterApiResponse.FromModel(config.Filter) : null,
        Delimiter = config.Delimiter,
        OrderBy = config.OrderBy
    };

    private static string FormatAggregation(RollupAggregation aggregation)
    {
        return aggregation switch
        {
            RollupAggregation.Count => "count",
            RollupAggregation.CountValues => "count-values",
            RollupAggregation.CountEmpty => "count-empty",
            RollupAggregation.Sum => "sum",
            RollupAggregation.Average => "average",
            RollupAggregation.Min => "min",
            RollupAggregation.Max => "max",
            RollupAggregation.StringConcat => "string-concat",
            RollupAggregation.ArrayValues => "array-values",
            RollupAggregation.PercentChecked => "percent-checked",
            RollupAggregation.PercentUnchecked => "percent-unchecked",
            RollupAggregation.EarliestDate => "earliest-date",
            RollupAggregation.LatestDate => "latest-date",
            RollupAggregation.DateRange => "date-range",
            RollupAggregation.AllTrue => "all-true",
            RollupAggregation.AnyTrue => "any-true",
            _ => "count"
        };
    }
}

/// <summary>
/// Rollup filter configuration in API responses.
/// </summary>
public sealed record RollupFilterApiResponse
{
    /// <summary>
    /// The field being filtered.
    /// </summary>
    public required string Field { get; init; }

    /// <summary>
    /// The comparison operator.
    /// </summary>
    public required string Operator { get; init; }

    /// <summary>
    /// The comparison value.
    /// </summary>
    public object? Value { get; init; }

    public static RollupFilterApiResponse FromModel(RollupFilter filter) => new()
    {
        Field = filter.Field,
        Operator = FormatOperator(filter.Operator),
        Value = filter.Value
    };

    private static string FormatOperator(FilterOperator op)
    {
        return op switch
        {
            FilterOperator.Equals => "eq",
            FilterOperator.NotEquals => "neq",
            FilterOperator.GreaterThan => "gt",
            FilterOperator.GreaterThanOrEquals => "gte",
            FilterOperator.LessThan => "lt",
            FilterOperator.LessThanOrEquals => "lte",
            FilterOperator.Contains => "contains",
            FilterOperator.StartsWith => "starts-with",
            FilterOperator.EndsWith => "ends-with",
            FilterOperator.IsNull => "is-null",
            FilterOperator.IsNotNull => "is-not-null",
            FilterOperator.In => "in",
            FilterOperator.NotIn => "not-in",
            _ => "eq"
        };
    }
}

/// <summary>
/// Formula configuration in API responses.
/// </summary>
public sealed record FormulaConfigApiResponse
{
    /// <summary>
    /// The formula expression.
    /// </summary>
    public required string Formula { get; init; }

    /// <summary>
    /// The return type of the formula.
    /// </summary>
    public required string ReturnType { get; init; }

    /// <summary>
    /// What a row reads when an operation of the formula has no result for it: <c>fail</c> or <c>null</c>.
    /// </summary>
    public required string OnUndefined { get; init; }

    /// <summary>
    /// Fields referenced by the formula.
    /// </summary>
    public IReadOnlyList<string> Dependencies { get; init; } = [];

    /// <summary>
    /// Whether the formula contains volatile functions (NOW(), TODAY(), etc.).
    /// </summary>
    public bool IsVolatile { get; init; }

    /// <summary>
    /// Format string for output (e.g., currency, percentage).
    /// </summary>
    public string? OutputFormat { get; init; }

    public static FormulaConfigApiResponse FromModel(FormulaColumnConfig config) => new()
    {
        Formula = config.Formula,
        ReturnType = config.ReturnType.ToString().ToLowerInvariant(),
        OnUndefined = config.OnUndefined == FormulaUndefined.Null ? "null" : "fail",
        Dependencies = config.Dependencies,
        IsVolatile = config.IsVolatile,
        OutputFormat = config.OutputFormat
    };
}

/// <summary>
/// Index API response.
/// </summary>
public sealed record IndexApiResponse
{
    public Guid Id { get; init; }
    public required string Name { get; init; }
    public required IReadOnlyList<string> Columns { get; init; }
    public required string Type { get; init; }
    public bool Unique { get; init; }

    public static IndexApiResponse FromMetadata(IndexMetadata index) => new()
    {
        Id = index.IndexId,
        Name = index.LogicalName,
        Columns = index.Columns.Select(c => c.LogicalName).ToList(),
        Type = index.IndexType.ToString().ToLowerInvariant(),
        Unique = index.IsUnique
    };
}

/// <summary>
/// Relation API response.
/// </summary>
public sealed record RelationApiResponse
{
    public Guid Id { get; init; }
    public required string Name { get; init; }
    public Guid SourceTableId { get; init; }
    public Guid SourceColumnId { get; init; }
    public Guid TargetTableId { get; init; }
    public Guid TargetColumnId { get; init; }
    public required string Type { get; init; }
    public required string OnDelete { get; init; }

    /// <summary>
    /// Whether writes are validated against this relation. Echoed back so a caller can see what it
    /// actually got rather than what it asked for.
    /// </summary>
    public bool EnforceOnWrite { get; init; }

    /// <summary>
    /// Whether cascade behaviour is handled by the application layer.
    /// </summary>
    public bool VirtualCascade { get; init; }

    public static RelationApiResponse FromMetadata(RelationMetadata relation) => new()
    {
        Id = relation.RelationId,
        Name = relation.LogicalName,
        SourceTableId = relation.SourceTableId,
        SourceColumnId = relation.SourceColumnId,
        TargetTableId = relation.TargetTableId,
        TargetColumnId = relation.TargetColumnId,
        Type = relation.RelationType.ToString().ToLowerInvariant(),
        OnDelete = relation.OnDelete.ToString().ToLowerInvariant(),
        EnforceOnWrite = relation.EnforceOnWrite,
        VirtualCascade = relation.VirtualCascade
    };
}

#endregion

#region Data API Models

/// <summary>
/// Query parameters for data list endpoint.
/// </summary>
public sealed record DataQueryParameters
{
    /// <summary>
    /// Comma-separated list of columns to select.
    /// </summary>
    public string? Select { get; init; }

    /// <summary>
    /// Filter conditions, one <c>column:op:value</c> per repeated <c>filter</c> parameter; all apply.
    /// </summary>
    public string[]? Filter { get; init; }

    /// <summary>
    /// Order by columns (column:asc or column:desc).
    /// </summary>
    public string? OrderBy { get; init; }

    /// <summary>
    /// Page number (1-based).
    /// </summary>
    public int Page { get; init; } = 1;

    /// <summary>
    /// Page size (default: 50, max: 1000).
    /// </summary>
    public int PageSize { get; init; } = 50;

    /// <summary>
    /// Rows to skip before the first one returned, instead of <see cref="Page"/> — a slice that does not
    /// start on a page boundary. Not with a page other than 1.
    /// </summary>
    public int? Offset { get; init; }

    /// <summary>
    /// Full-text search query. Searches across all text-type columns using case-insensitive matching.
    /// </summary>
    public string? Search { get; init; }

    /// <summary>
    /// Filter by row state: "draft", "valid", "error", or "all".
    /// Only applies to tables with RowStateEnabled.
    /// Default: "valid" (excludes draft and error rows).
    /// </summary>
    public string? State { get; init; }

    /// <summary>
    /// On a table created with soft delete, also return the rows a delete has marked
    /// (<c>_deleted_at</c> set). Default <c>false</c>: a list shows the rows that exist.
    /// </summary>
    public bool IncludeDeleted { get; init; }

    /// <summary>
    /// Count the rows the list matches and return the number as <c>pagination.totalCount</c> (and
    /// <c>totalPages</c>). Default <c>false</c>: the list does not count — a second statement over every
    /// matching row — and <c>hasNext</c> still says whether more rows follow.
    /// </summary>
    public bool Count { get; init; }
}

/// <summary>
/// Data record response with ID.
/// </summary>
public sealed record DataRecordResponse
{
    public Guid Id { get; init; }
    public required IDictionary<string, object?> Data { get; init; }
}

#endregion

#region Batch API Models

/// <summary>
/// Batch operation request.
/// </summary>
public sealed record BatchRequest
{
    public required IReadOnlyList<BatchOperation> Operations { get; init; }
}

/// <summary>
/// Single operation in a batch.
/// </summary>
public sealed record BatchOperation
{
    public required string Method { get; init; } // INSERT, UPDATE, DELETE, UPSERT
    public required string Table { get; init; }
    public Guid? Id { get; init; }
    public IDictionary<string, object?>? Data { get; init; }
    public IReadOnlyList<string>? KeyColumns { get; init; }
}

/// <summary>
/// Batch operation response.
/// </summary>
public sealed record BatchResponse
{
    public required IReadOnlyList<BatchOperationResult> Results { get; init; }
    public int SuccessCount { get; init; }
    public int FailureCount { get; init; }
}

/// <summary>
/// Result of a single batch operation.
/// </summary>
public sealed record BatchOperationResult
{
    public int Index { get; init; }
    public bool Success { get; init; }
    public IDictionary<string, object?>? Data { get; init; }
    public string? Error { get; init; }
    public int? AffectedRows { get; init; }
}

#endregion

#region Transaction API Models

/// <summary>
/// Cross-entity transaction request with $ref support.
/// </summary>
public sealed record TransactionApiRequest
{
    /// <summary>
    /// List of operations to execute atomically in order.
    /// </summary>
    public required IReadOnlyList<TransactionOperationApiRequest> Operations { get; init; }

    /// <summary>
    /// Optional timeout in milliseconds. Default: 30000 (30 seconds).
    /// </summary>
    public int? TimeoutMs { get; init; }

    /// <summary>
    /// When true, returns full record data for each operation.
    /// </summary>
    public bool ReturnFullRecords { get; init; }
}

/// <summary>
/// Single operation within a transaction.
/// </summary>
public sealed record TransactionOperationApiRequest
{
    /// <summary>
    /// Operation type: INSERT, UPDATE, DELETE, or UPSERT.
    /// </summary>
    public required string Method { get; init; }

    /// <summary>
    /// The table name to operate on.
    /// </summary>
    public required string Table { get; init; }

    /// <summary>
    /// The data for INSERT/UPDATE/UPSERT operations.
    /// Values can contain $ref expressions like "$order._id".
    /// </summary>
    public IDictionary<string, object?>? Data { get; init; }

    /// <summary>
    /// Record ID for UPDATE/DELETE operations.
    /// Can be a GUID or a $ref expression like "$order._id".
    /// </summary>
    public object? Id { get; init; }

    /// <summary>
    /// Reference name for this operation's result.
    /// Other operations can reference using $[ref].[property].
    /// </summary>
    public string? Ref { get; init; }

    /// <summary>
    /// Key columns for UPSERT operations.
    /// </summary>
    public IReadOnlyList<string>? KeyColumns { get; init; }

    /// <summary>
    /// Write mode: "default" or "draft".
    /// </summary>
    public string? Mode { get; init; }
}

/// <summary>
/// Transaction result response.
/// </summary>
public sealed record TransactionApiResponse
{
    /// <summary>
    /// Whether the entire transaction succeeded.
    /// </summary>
    public bool Success { get; init; }

    /// <summary>
    /// Results for each operation in order.
    /// </summary>
    public required IReadOnlyList<TransactionOperationApiResult> Results { get; init; }

    /// <summary>
    /// Error message if the transaction failed.
    /// </summary>
    public string? Error { get; init; }

    /// <summary>
    /// Index of the operation that caused the failure.
    /// </summary>
    public int? FailedOperationIndex { get; init; }
}

/// <summary>
/// Result of a single operation within a transaction.
/// </summary>
public sealed record TransactionOperationApiResult
{
    public int Index { get; init; }
    public bool Success { get; init; }
    public string? Ref { get; init; }
    public Guid? Id { get; init; }
    public IDictionary<string, object?>? Data { get; init; }
    public int AffectedRows { get; init; }
    public string? Error { get; init; }
    public IReadOnlyList<ValidationErrorApi>? ValidationErrors { get; init; }
}

/// <summary>
/// Validation error in API response.
/// </summary>
public sealed record ValidationErrorApi
{
    public required string Field { get; init; }
    public required string Code { get; init; }
    public required string Message { get; init; }
}

/// <summary>
/// Request to finalize (validate) records.
/// </summary>
public sealed record FinalizeApiRequest
{
    /// <summary>
    /// Record IDs to finalize. If empty, finalizes a single record via URL parameter.
    /// </summary>
    public IReadOnlyList<Guid>? RecordIds { get; init; }
}

/// <summary>
/// Response for finalize operations.
/// </summary>
public sealed record FinalizeApiResponse
{
    public required IReadOnlyList<FinalizeResultApi> Results { get; init; }
    public int ValidCount { get; init; }
    public int ErrorCount { get; init; }
}

/// <summary>
/// Result of a single finalize operation.
/// </summary>
public sealed record FinalizeResultApi
{
    public Guid RecordId { get; init; }
    public bool Success { get; init; }
    public string NewState { get; init; } = "valid";
    public IReadOnlyList<RowValidationErrorApi>? Errors { get; init; }
    public IDictionary<string, object?>? Data { get; init; }
}

/// <summary>
/// Row validation error in API response.
/// </summary>
public sealed record RowValidationErrorApi
{
    public required string Column { get; init; }
    public required string Error { get; init; }
    public required string Message { get; init; }
    public object? AttemptedValue { get; init; }
}

#endregion

#region Webhook API Models

/// <summary>
/// Request to create a webhook.
/// </summary>
public sealed record CreateWebhookApiRequest
{
    public required string Name { get; init; }
    public required string Table { get; init; }
    public required string Url { get; init; }
    public IReadOnlyList<string>? Events { get; init; }
    public System.Text.Json.JsonDocument? Filter { get; init; }
    public System.Text.Json.JsonDocument? Headers { get; init; }
}

/// <summary>
/// Request to update a webhook.
/// </summary>
public sealed record UpdateWebhookApiRequest
{
    public string? Url { get; init; }
    public IReadOnlyList<string>? Events { get; init; }
    public System.Text.Json.JsonDocument? Filter { get; init; }
    public System.Text.Json.JsonDocument? Headers { get; init; }
    public bool? IsActive { get; init; }
}

/// <summary>
/// Webhook API response.
/// </summary>
public sealed record WebhookApiResponse
{
    public Guid Id { get; init; }
    public required string Name { get; init; }
    public required string Table { get; init; }
    public required string Url { get; init; }
    public string? Secret { get; init; }
    public required IReadOnlyList<string> Events { get; init; }
    public System.Text.Json.JsonDocument? Filter { get; init; }
    public System.Text.Json.JsonDocument? Headers { get; init; }
    public bool IsActive { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>
/// Response for secret regeneration.
/// </summary>
public sealed record RegenerateSecretResponse
{
    public required string Secret { get; init; }
}

/// <summary>
/// Webhook delivery API response.
/// </summary>
public sealed record DeliveryApiResponse
{
    public Guid Id { get; init; }
    public required string Event { get; init; }
    public Guid? RecordId { get; init; }
    public required string Status { get; init; }
    public int AttemptCount { get; init; }
    public int? HttpStatusCode { get; init; }
    public string? ErrorMessage { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? DeliveredAt { get; init; }
}

/// <summary>
/// Dead Letter Queue message API response.
/// </summary>
public sealed record DlqMessageApiResponse
{
    public Guid DlqId { get; init; }
    public Guid DeliveryId { get; init; }
    public Guid WebhookId { get; init; }
    public Guid? RecordId { get; init; }
    public required string Event { get; init; }
    public required string Reason { get; init; }
    public int AttemptCount { get; init; }
    public int? LastHttpStatusCode { get; init; }
    public string? LastErrorMessage { get; init; }
    public required string Status { get; init; }
    public string? ResolutionNotes { get; init; }
    public DateTimeOffset DlqAt { get; init; }
    public DateTimeOffset? ResolvedAt { get; init; }
}

/// <summary>
/// DLQ statistics API response.
/// </summary>
public sealed record DlqStatisticsApiResponse
{
    public int TotalMessages { get; init; }
    public int PendingReviewCount { get; init; }
    public int ResolvedCount { get; init; }
    public int ArchivedCount { get; init; }
    public IReadOnlyDictionary<string, int> ByReason { get; init; } = new Dictionary<string, int>();
    public IReadOnlyDictionary<Guid, int> ByWebhook { get; init; } = new Dictionary<Guid, int>();
    public DateTimeOffset? OldestPendingAt { get; init; }
}

/// <summary>
/// Request to resolve a DLQ message.
/// </summary>
public sealed record ResolveDlqApiRequest
{
    public required string ResolutionNotes { get; init; }
    public Guid? ResolvedBy { get; init; }
}

/// <summary>
/// Response for DLQ archive operation.
/// </summary>
public sealed record ArchiveDlqApiResponse
{
    public int ArchivedCount { get; init; }
}

#endregion

#region Bulk Import/Export API Models

/// <summary>
/// Request to start a CSV import.
/// </summary>
public sealed record CsvImportApiRequest
{
    public char Delimiter { get; init; } = ',';
    public bool HasHeader { get; init; } = true;
    public string? DateFormat { get; init; }
    public bool TrimWhitespace { get; init; } = true;
    public string NullHandling { get; init; } = "empty-as-null";
    public string DuplicateHandling { get; init; } = "insert";
    public IReadOnlyList<string>? KeyColumns { get; init; }
}

/// <summary>
/// Request to start a JSON import.
/// </summary>
public sealed record JsonImportApiRequest
{
    public string? DateFormat { get; init; }
    public string DuplicateHandling { get; init; } = "insert";
    public IReadOnlyList<string>? KeyColumns { get; init; }
}

/// <summary>
/// Request to start a CSV export.
/// </summary>
public sealed record CsvExportApiRequest
{
    public char Delimiter { get; init; } = ',';
    public bool IncludeHeader { get; init; } = true;
    public string? DateFormat { get; init; }
    public IReadOnlyList<string>? Columns { get; init; }
}

/// <summary>
/// Request to start a JSON export.
/// </summary>
public sealed record JsonExportApiRequest
{
    public bool Pretty { get; init; }
    public string? DateFormat { get; init; }
    public IReadOnlyList<string>? Columns { get; init; }
}

/// <summary>
/// Request to start an XLSX export.
/// </summary>
public sealed record XlsxExportApiRequest
{
    public string SheetName { get; init; } = "Data";
    public bool IncludeHeader { get; init; } = true;
    public IReadOnlyList<string>? Columns { get; init; }
}

/// <summary>
/// Import job API response.
/// </summary>
public sealed record ImportJobApiResponse
{
    public Guid JobId { get; init; }
    public required string TableName { get; init; }
    public required string Format { get; init; }
    public required string Status { get; init; }
    public long TotalRows { get; init; }
    public long ProcessedRows { get; init; }
    public long SuccessCount { get; init; }
    public long ErrorCount { get; init; }
    public string? ErrorMessage { get; init; }
    public IReadOnlyList<ImportRowErrorApiResponse>? ErrorDetails { get; init; }
    public bool ErrorDetailsTruncated { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public double PercentComplete => TotalRows > 0 ? (double)ProcessedRows / TotalRows * 100 : 0;
}

/// <summary>
/// Why a single row failed during a bulk import.
/// </summary>
public sealed record ImportRowErrorApiResponse
{
    public long RowNumber { get; init; }
    public required string Error { get; init; }
}

/// <summary>
/// Export job API response.
/// </summary>
public sealed record ExportJobApiResponse
{
    public Guid JobId { get; init; }
    public required string TableName { get; init; }
    public required string Format { get; init; }
    public required string Status { get; init; }
    public long TotalRows { get; init; }
    public long ProcessedRows { get; init; }
    public long? FileSize { get; init; }
    public string? ErrorMessage { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public double PercentComplete => TotalRows > 0 ? (double)ProcessedRows / TotalRows * 100 : 0;
}

/// <summary>
/// Job progress API response.
/// </summary>
public sealed record JobProgressApiResponse
{
    public Guid JobId { get; init; }
    public required string Status { get; init; }
    public long TotalRows { get; init; }
    public long ProcessedRows { get; init; }
    public long SuccessCount { get; init; }
    public long ErrorCount { get; init; }
    public double PercentComplete { get; init; }
    public TimeSpan? EstimatedTimeRemaining { get; init; }
}

#endregion

#region Project API Models

/// <summary>
/// Request to create a new project.
/// </summary>
public sealed record CreateProjectApiRequest
{
    /// <summary>
    /// Optional pre-defined project ID. If null, a new GUID is generated.
    /// <para>
    /// Supplying it lets a deployment name the project in its own configuration instead of
    /// discovering the id at runtime: the same value can be written into the manifest that
    /// creates the project and into the one that scopes requests to it.
    /// </para>
    /// </summary>
    public Guid? ProjectId { get; init; }

    /// <summary>
    /// Human-readable project name.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// URL-safe unique identifier. If null, will be generated from name.
    /// </summary>
    public string? Slug { get; init; }

    /// <summary>
    /// Optional project settings.
    /// </summary>
    public ProjectSettingsApiModel? Settings { get; init; }
}

/// <summary>
/// Request to update an existing project.
/// </summary>
public sealed record UpdateProjectApiRequest
{
    /// <summary>
    /// New project name (optional).
    /// </summary>
    public string? Name { get; init; }

    /// <summary>
    /// Updated settings (optional). Null means no change.
    /// </summary>
    public ProjectSettingsApiModel? Settings { get; init; }
}

/// <summary>
/// Project settings API model.
/// </summary>
public sealed record ProjectSettingsApiModel
{
    public string? DefaultLocale { get; init; }
    public string? Timezone { get; init; }
    public bool EnableAuditLog { get; init; } = true;

    /// <summary>
    /// Days of audit history to keep. Omit or null to keep everything.
    /// </summary>
    public int? AuditLogRetentionDays { get; init; }

    /// <summary>
    /// Whether relations created without stating <c>enforceOnWrite</c> are checked on write.
    /// True unless the project says otherwise; a relation that states its own value overrides it.
    /// </summary>
    public bool DefaultEnforceOnWrite { get; init; } = true;

    public Dictionary<string, string>? Metadata { get; init; }

    public static ProjectSettingsApiModel? FromModel(ProjectSettings? settings)
    {
        if (settings is null)
            return null;
        return new ProjectSettingsApiModel
        {
            DefaultLocale = settings.DefaultLocale,
            Timezone = settings.Timezone,
            EnableAuditLog = settings.EnableAuditLog,
            AuditLogRetentionDays = settings.AuditLogRetentionDays,
            DefaultEnforceOnWrite = settings.DefaultEnforceOnWrite,
            Metadata = settings.Metadata
        };
    }

    public ProjectSettings ToModel() => new()
    {
        DefaultLocale = DefaultLocale,
        Timezone = Timezone,
        EnableAuditLog = EnableAuditLog,
        AuditLogRetentionDays = AuditLogRetentionDays,
        DefaultEnforceOnWrite = DefaultEnforceOnWrite,
        Metadata = Metadata
    };
}

/// <summary>
/// Project API response.
/// </summary>
public sealed record ProjectApiResponse
{
    public Guid Id { get; init; }
    public required string Name { get; init; }
    public required string Slug { get; init; }
    public required string SystemSchema { get; init; }
    public required string DataSchema { get; init; }
    public required string Status { get; init; }
    public ProjectSettingsApiModel? Settings { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }

    public static ProjectApiResponse FromModel(Project project) => new()
    {
        Id = project.ProjectId,
        Name = project.Name,
        Slug = project.Slug,
        SystemSchema = project.SystemSchema,
        DataSchema = project.DataSchema,
        Status = project.Status.ToString().ToLowerInvariant(),
        Settings = ProjectSettingsApiModel.FromModel(project.Settings),
        CreatedAt = project.CreatedAt,
        UpdatedAt = project.UpdatedAt
    };
}

/// <summary>
/// Project statistics API response.
/// </summary>
public sealed record ProjectStatsApiResponse
{
    public Guid ProjectId { get; init; }
    public required SchemaStatsApiResponse SystemSchemaStats { get; init; }
    public required SchemaStatsApiResponse DataSchemaStats { get; init; }
    public long TotalSizeBytes { get; init; }
    public int TotalTableCount { get; init; }

    public static ProjectStatsApiResponse FromModel(ProjectSchemaStats stats) => new()
    {
        ProjectId = stats.ProjectId,
        SystemSchemaStats = SchemaStatsApiResponse.FromModel(stats.SystemSchemaStats),
        DataSchemaStats = SchemaStatsApiResponse.FromModel(stats.DataSchemaStats),
        TotalSizeBytes = stats.TotalSizeBytes,
        TotalTableCount = stats.TotalTableCount
    };
}

/// <summary>
/// Schema statistics API response.
/// </summary>
public sealed record SchemaStatsApiResponse
{
    public required string SchemaName { get; init; }
    public int TableCount { get; init; }
    public int IndexCount { get; init; }
    public long TotalSizeBytes { get; init; }
    public long DataSizeBytes { get; init; }
    public long IndexSizeBytes { get; init; }
    public DateTimeOffset? LastModified { get; init; }

    public static SchemaStatsApiResponse FromModel(SchemaStats stats) => new()
    {
        SchemaName = stats.SchemaName,
        TableCount = stats.TableCount,
        IndexCount = stats.IndexCount,
        TotalSizeBytes = stats.TotalSizeBytes,
        DataSizeBytes = stats.DataSizeBytes,
        IndexSizeBytes = stats.IndexSizeBytes,
        LastModified = stats.LastModified
    };
}

/// <summary>
/// Schema health report API response.
/// </summary>
public sealed record SchemaHealthApiResponse
{
    public Guid ProjectId { get; init; }
    public bool IsHealthy { get; init; }
    public required IReadOnlyList<SchemaHealthIssueApiResponse> Issues { get; init; }
    public DateTimeOffset CheckedAt { get; init; }

    public static SchemaHealthApiResponse FromModel(SchemaHealthReport report) => new()
    {
        ProjectId = report.ProjectId,
        IsHealthy = report.IsHealthy,
        Issues = report.Issues.Select(SchemaHealthIssueApiResponse.FromModel).ToList(),
        CheckedAt = report.CheckedAt
    };
}

/// <summary>
/// Schema health issue API response.
/// </summary>
public sealed record SchemaHealthIssueApiResponse
{
    public required string Code { get; init; }
    public required string Message { get; init; }
    public required string Severity { get; init; }
    public string? AffectedObject { get; init; }

    public static SchemaHealthIssueApiResponse FromModel(SchemaHealthIssue issue) => new()
    {
        Code = issue.Code,
        Message = issue.Message,
        Severity = issue.Severity.ToString().ToLowerInvariant(),
        AffectedObject = issue.AffectedObject
    };
}

/// <summary>
/// Query parameters for project list endpoint.
/// </summary>
public sealed record ProjectQueryParameters
{
    /// <summary>
    /// Filter by status.
    /// </summary>
    public string? Status { get; init; }

    /// <summary>
    /// Page number (1-based).
    /// </summary>
    public int Page { get; init; } = 1;

    /// <summary>
    /// Page size (default: 50, max: 100).
    /// </summary>
    public int PageSize { get; init; } = 50;

    /// <summary>Count the projects the list matches, as on the data routes. Default <c>false</c>.</summary>
    public bool Count { get; init; }
}

#endregion

#region Aggregation API Models

/// <summary>
/// Request to perform aggregation on a table.
/// </summary>
public sealed record AggregationApiRequest
{
    /// <summary>
    /// Aggregation columns to compute (COUNT, SUM, AVG, MIN, MAX).
    /// </summary>
    public required IReadOnlyList<AggregationColumnApiRequest> Aggregations { get; init; }

    /// <summary>
    /// Columns to group by (logical names).
    /// </summary>
    public IReadOnlyList<string> GroupBy { get; init; } = [];

    /// <summary>
    /// Filter conditions (applied before grouping).
    /// </summary>
    public IReadOnlyList<QueryFilterConditionApiRequest>? Filter { get; init; }

    /// <summary>
    /// Having conditions (applied after grouping).
    /// </summary>
    public IReadOnlyList<HavingConditionApiRequest>? Having { get; init; }

    /// <summary>
    /// Order by specifications.
    /// </summary>
    public IReadOnlyList<AggregationOrderByApiRequest>? OrderBy { get; init; }

    /// <summary>
    /// Maximum number of groups to return.
    /// </summary>
    public int? Limit { get; init; }

    /// <summary>
    /// Number of groups to skip.
    /// </summary>
    public int? Offset { get; init; }

    /// <summary>
    /// Converts to core AggregationRequest model.
    /// </summary>
    public AggregationRequest ToModel() => new()
    {
        Aggregations = Aggregations.Select(a => a.ToModel()).ToList(),
        GroupBy = GroupBy,
        Filter = Filter?.Select(f => f.ToModel()).ToList(),
        Having = Having?.Select(h => h.ToModel()).ToList(),
        OrderBy = OrderBy?.Select(o => o.ToModel()).ToList(),
        Limit = Limit,
        Offset = Offset
    };
}

/// <summary>
/// Aggregation column specification.
/// </summary>
public sealed record AggregationColumnApiRequest
{
    /// <summary>
    /// Aggregation function: count, countDistinct, sum, avg, min, max, arrayAgg.
    /// </summary>
    public required string Function { get; init; }

    /// <summary>
    /// Column to aggregate (null for COUNT(*)).
    /// </summary>
    public string? Column { get; init; }

    /// <summary>
    /// Alias for the result column.
    /// </summary>
    public required string Alias { get; init; }

    /// <summary>
    /// Whether to use DISTINCT.
    /// </summary>
    public bool Distinct { get; init; }

    /// <summary>
    /// For arrayAgg only: at most this many values per group, the first in the array's order.
    /// </summary>
    public int? Limit { get; init; }

    /// <summary>
    /// For arrayAgg only: the order the array follows, as comma-separated <c>column [asc|desc]</c> terms; the collected column, ascending, by default.
    /// </summary>
    public string? OrderBy { get; init; }

    /// <summary>
    /// Converts to core AggregationColumn model.
    /// </summary>
    public AggregationColumn ToModel() => new()
    {
        Function = ParseAggregateFunction(Function),
        Column = Column,
        Alias = Alias,
        Distinct = Distinct,
        Limit = Limit,
        OrderBy = OrderBy
    };

    private static AggregateFunction ParseAggregateFunction(string function)
    {
        return function.ToLowerInvariant() switch
        {
            "count" => AggregateFunction.Count,
            "countdistinct" or "count_distinct" or "count-distinct" => AggregateFunction.CountDistinct,
            "sum" => AggregateFunction.Sum,
            "avg" or "average" => AggregateFunction.Avg,
            "min" => AggregateFunction.Min,
            "max" => AggregateFunction.Max,
            "arrayagg" or "array_agg" or "array-agg" => AggregateFunction.ArrayAgg,
            _ => throw new ArgumentException($"Unknown aggregate function: {function}")
        };
    }
}

/// <summary>
/// Filter condition for aggregation WHERE clause.
/// </summary>
public sealed record QueryFilterConditionApiRequest
{
    /// <summary>
    /// Column to filter on (logical name).
    /// </summary>
    public required string Column { get; init; }

    /// <summary>
    /// Filter operator: eq, neq, gt, gte, lt, lte, like, ilike, contains, startswith, endswith, isnull, isnotnull
    /// (the last two take no value).
    /// </summary>
    public required string Operator { get; init; }

    /// <summary>
    /// Value to compare against.
    /// </summary>
    public object? Value { get; init; }

    /// <summary>
    /// Converts to core FilterCondition model.
    /// </summary>
    public MorphDB.Core.Abstractions.FilterCondition ToModel() => new()
    {
        Column = Column,
        Operator = ApiModelExtensions.ParseFilterOperator(Operator),
        Value = ApiModelExtensions.ParseFilterOperator(Operator) is var op && op.TakesRelatedRows()
            ? RelatedRowsJson.ForOperator(op, Value)
            : ApiModelExtensions.NormalizeJsonValue(Value)
    };
}

/// <summary>
/// Having condition for aggregation results.
/// </summary>
public sealed record HavingConditionApiRequest
{
    /// <summary>
    /// Aggregation alias to filter on.
    /// </summary>
    public required string Alias { get; init; }

    /// <summary>
    /// Comparison operator: eq, neq, gt, gte, lt, lte.
    /// </summary>
    public required string Operator { get; init; }

    /// <summary>
    /// Value to compare against.
    /// </summary>
    public required object Value { get; init; }

    /// <summary>
    /// Converts to core HavingCondition model.
    /// </summary>
    public HavingCondition ToModel() => new()
    {
        Alias = Alias,
        Operator = ApiModelExtensions.ParseFilterOperator(Operator),
        Value = Value is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Number } number
            ? FilterExpressions.HavingNumber(Alias, number)
            : ApiModelExtensions.NormalizeJsonValue(Value)!
    };
}

/// <summary>
/// Order by specification for aggregation results.
/// </summary>
public sealed record AggregationOrderByApiRequest
{
    /// <summary>
    /// Column name or aggregation alias.
    /// </summary>
    public required string Column { get; init; }

    /// <summary>
    /// Sort direction: asc or desc.
    /// </summary>
    public string Direction { get; init; } = "asc";

    /// <summary>
    /// Converts to core AggregationOrderBy model.
    /// </summary>
    public AggregationOrderBy ToModel() => new()
    {
        Column = Column,
        Descending = OrderExpressions.IsDescending(Direction, Column)
    };
}

/// <summary>
/// Aggregation result response.
/// </summary>
public sealed record AggregationApiResponse
{
    /// <summary>
    /// Aggregated data rows.
    /// </summary>
    public required IReadOnlyList<IDictionary<string, object?>> Data { get; init; }

    /// <summary>
    /// Total number of groups (before limit/offset).
    /// </summary>
    public long? TotalGroups { get; init; }

    /// <summary>
    /// Execution metadata.
    /// </summary>
    public AggregationMetadataApiResponse? Metadata { get; init; }

    public static AggregationApiResponse FromResult(AggregationResult result) => new()
    {
        Data = result.Data,
        TotalGroups = result.TotalGroups,
        Metadata = result.Metadata != null
            ? AggregationMetadataApiResponse.FromModel(result.Metadata)
            : null
    };
}

/// <summary>
/// Aggregation execution metadata.
/// </summary>
public sealed record AggregationMetadataApiResponse
{
    /// <summary>
    /// Number of rows scanned.
    /// </summary>
    public long RowsScanned { get; init; }

    /// <summary>
    /// Execution time in milliseconds.
    /// </summary>
    public double ExecutionTimeMs { get; init; }

    public static AggregationMetadataApiResponse FromModel(AggregationMetadata metadata) => new()
    {
        RowsScanned = metadata.RowsScanned,
        ExecutionTimeMs = metadata.ExecutionTimeMs
    };
}

#endregion

#region Complex Query API Models

/// <summary>
/// Request for complex queries with AND/OR filter support.
/// </summary>
public sealed record ComplexQueryApiRequest
{
    /// <summary>
    /// Filter tree with AND/OR support.
    /// </summary>
    public FilterNode? Filter { get; init; }

    /// <summary>
    /// Columns to select. Null selects all.
    /// </summary>
    public IReadOnlyList<string>? Select { get; init; }

    /// <summary>
    /// Order by expressions (column:asc or column:desc).
    /// </summary>
    public IReadOnlyList<string>? OrderBy { get; init; }

    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 20;

    /// <summary>
    /// Rows to skip before the first one returned, instead of <see cref="Page"/> — a slice that does not
    /// start on a page boundary. Not with a page other than 1.
    /// </summary>
    public int? Offset { get; init; }

    /// <summary>
    /// On a table created with soft delete, also return the rows a delete has marked. Default <c>false</c>.
    /// </summary>
    public bool IncludeDeleted { get; init; }

    /// <summary>Count the rows the query matches, as on the <c>GET</c> route. Default <c>false</c>.</summary>
    public bool Count { get; init; }
}

/// <summary>
/// A filter node that can be a condition or a logical group (AND/OR), named by its <c>$type</c>.
/// </summary>
[JsonConverter(typeof(FilterNodeJsonConverter))]
public abstract record FilterNode;

/// <summary>
/// Reads a <see cref="FilterNode"/> by its <c>$type</c>, and refuses a node that names no kind or one it does
/// not know as a malformed body (400). The serializer's own polymorphism answered a node without <c>$type</c>
/// with a <see cref="NotSupportedException"/> — an abstract type cannot be made — which surfaced as a 500.
/// </summary>
internal sealed class FilterNodeJsonConverter : JsonConverter<FilterNode>
{
    private const string Discriminator = "$type";

    public override FilterNode? Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options)
    {
        using var document = System.Text.Json.JsonDocument.ParseValue(ref reader);
        var node = document.RootElement;
        if (node.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            throw new System.Text.Json.JsonException($"A filter node is a JSON object, and this one is a JSON {node.ValueKind.ToString().ToLowerInvariant()}.");
        }

        var kind = node.TryGetProperty(Discriminator, out var named) && named.ValueKind == System.Text.Json.JsonValueKind.String
            ? named.GetString()
            : null;
        var type = kind switch
        {
            "condition" => typeof(QueryFilterCondition),
            "group" => typeof(QueryFilterGroup),
            null => throw new System.Text.Json.JsonException(
                "A filter node names its kind with \"$type\": \"condition\" (column, operator, value) or \"group\" (logic, filters)."),
            _ => throw new System.Text.Json.JsonException(
                $"A filter node's \"$type\" is \"condition\" or \"group\", not \"{kind}\"."),
        };

        // The node without its discriminator, so the concrete type's own reading — unknown members refused —
        // applies to the rest.
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var member in node.EnumerateObject())
            {
                if (member.Name != Discriminator)
                {
                    member.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return (FilterNode?)System.Text.Json.JsonSerializer.Deserialize(buffer.WrittenSpan, options.GetTypeInfo(type));
    }

    public override void Write(System.Text.Json.Utf8JsonWriter writer, FilterNode value, System.Text.Json.JsonSerializerOptions options)
    {
        var kind = value switch
        {
            QueryFilterCondition => "condition",
            QueryFilterGroup => "group",
            _ => throw new System.Text.Json.JsonException($"A filter node of type {value.GetType().Name} has no kind."),
        };
        using var members = System.Text.Json.JsonSerializer.SerializeToDocument(value, options.GetTypeInfo(value.GetType()));
        writer.WriteStartObject();
        writer.WriteString(Discriminator, kind);
        foreach (var member in members.RootElement.EnumerateObject())
        {
            member.WriteTo(writer);
        }

        writer.WriteEndObject();
    }
}

/// <summary>
/// A single filter condition: column operator value.
/// </summary>
public sealed record QueryFilterCondition : FilterNode
{
    public required string Column { get; init; }
    public required string Operator { get; init; }
    public object? Value { get; init; }
}

/// <summary>
/// A logical group of filter nodes (AND/OR).
/// </summary>
public sealed record QueryFilterGroup : FilterNode
{
    /// <summary>
    /// Logical operator: "and" or "or".
    /// </summary>
    public required string Logic { get; init; }

    /// <summary>
    /// Child filter nodes.
    /// </summary>
    public required IReadOnlyList<FilterNode> Filters { get; init; }
}

#endregion


#region Changelog Response

/// <summary>
/// Schema change entry API response.
/// </summary>
public sealed record SchemaChangeApiResponse
{
    public Guid ChangeId { get; init; }
    public Guid TableId { get; init; }
    public string Operation { get; init; } = string.Empty;
    public int SchemaVersion { get; init; }
    public object Changes { get; init; } = new { };
    public string? PerformedBy { get; init; }
    public DateTimeOffset PerformedAt { get; init; }

    public static SchemaChangeApiResponse FromEntry(MorphDB.Npgsql.Services.SchemaChangeEntry entry) => new()
    {
        ChangeId = entry.ChangeId,
        TableId = entry.TableId,
        Operation = entry.Operation.ToString(),
        SchemaVersion = entry.SchemaVersion,
        Changes = WithoutPhysicalNames(entry.Changes),
        PerformedBy = entry.PerformedBy,
        PerformedAt = entry.PerformedAt
    };

    /// <summary>
    /// Earlier releases recorded physical table and column names in a change's details, and those
    /// rows are still in the log. A physical name is never part of an answer, so the property is
    /// dropped on the way out rather than trusted to be absent.
    /// </summary>
    private static object WithoutPhysicalNames(object changes)
    {
        if (changes is not System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Object } element)
        {
            return changes;
        }

        var kept = new System.Text.Json.Nodes.JsonObject();
        foreach (var property in element.EnumerateObject())
        {
            if (!property.Name.Equals("physicalName", StringComparison.OrdinalIgnoreCase))
            {
                kept[property.Name] = System.Text.Json.Nodes.JsonNode.Parse(property.Value.GetRawText());
            }
        }

        return kept;
    }
}

#endregion

#region Helper Extensions

public static class ApiModelExtensions
{
    /// <summary>
    /// Materializes a request value typed as <c>object</c> into a .NET value. System.Text.Json
    /// leaves such values as <see cref="System.Text.Json.JsonElement"/>, which no database driver
    /// accepts as a parameter — the aggregation Filter/Having paths shipped broken for exactly this
    /// reason (their tests sat skipped as "serialization needs debugging"). Strings stay strings;
    /// integers stay integral (an id must not become a double).
    /// </summary>
    public static object? NormalizeJsonValue(object? value)
    {
        if (value is not System.Text.Json.JsonElement element)
        {
            return value;
        }

        return element.ValueKind switch
        {
            System.Text.Json.JsonValueKind.String => element.GetString(),
            System.Text.Json.JsonValueKind.Number => FilterExpressions.Number(element),
            System.Text.Json.JsonValueKind.True => true,
            System.Text.Json.JsonValueKind.False => false,
            System.Text.Json.JsonValueKind.Null => null,
            System.Text.Json.JsonValueKind.Array => element.EnumerateArray()
                .Select(e => NormalizeJsonValue(e)).ToArray(),
            _ => element.GetRawText()
        };
    }

    public static MorphDataType ParseDataType(string type)
    {
        return type.ToLowerInvariant() switch
        {
            "text" or "string" => MorphDataType.Text,
            "longtext" => MorphDataType.LongText,
            "integer" or "int" => MorphDataType.Integer,
            "biginteger" or "bigint" or "long" => MorphDataType.BigInteger,
            "decimal" or "number" or "float" or "double" => MorphDataType.Decimal,
            "boolean" or "bool" => MorphDataType.Boolean,
            "date" => MorphDataType.Date,
            "datetime" or "timestamp" => MorphDataType.DateTime,
            "time" => MorphDataType.Time,
            "uuid" or "guid" => MorphDataType.Uuid,
            "json" or "jsonb" => MorphDataType.Json,
            "array" => MorphDataType.Array,
            "email" => MorphDataType.Email,
            "url" => MorphDataType.Url,
            "phone" => MorphDataType.Phone,
            _ => Enum.TryParse<MorphDataType>(type, ignoreCase: true, out var result)
                ? result
                : throw new ArgumentException(
                    $"Unknown data type '{type}'. Supported types: {SupportedDataTypes}.")
        };
    }

    /// <summary>
    /// Built by asking the store rather than written out. The hand-written list named fifteen of the
    /// thirty members the vocabulary has, so a caller who read it and picked from it was reading half
    /// the answer and every type added since had to be found some other way. Asking also keeps the
    /// two declared-but-unimplemented members out of it: naming a type here that is refused at
    /// column creation would send the caller down a path that cannot end.
    /// </summary>
    private static readonly string SupportedDataTypes = string.Join(
        ", ",
        Enum.GetValues<MorphDataType>()
            .Where(HasNativeType)
            .Select(type => type.ToString().ToLowerInvariant()));

    private static bool HasNativeType(MorphDataType type)
    {
        try
        {
            TypeMapper.ToNativeType(type);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    public static IndexType ParseIndexType(string type)
    {
        return type.ToLowerInvariant() switch
        {
            "btree" or "b-tree" => IndexType.BTree,
            "hash" => IndexType.Hash,
            "gist" => IndexType.GiST,
            "gin" => IndexType.GIN,
            "brin" => IndexType.BRIN,
            _ => throw new ArgumentException($"Unknown index type '{type}'. Supported types: btree, hash, gist, gin, brin.")
        };
    }

    public static RelationType ParseRelationType(string type)
    {
        return type.ToLowerInvariant().Replace("-", "").Replace("_", "") switch
        {
            "onetoone" => RelationType.OneToOne,
            // The same shape named from either end: the source column references one target row, which
            // many source rows may reference.
            "onetomany" or "manytoone" => RelationType.OneToMany,
            "manytomany" => RelationType.ManyToMany,
            // An unknown type used to read as one-to-many — a misspelt many-to-many got a physical
            // foreign key instead of a junction table.
            _ => throw new ArgumentException($"Unknown relation type '{type}'. Supported types: one-to-one, one-to-many (also written many-to-one), many-to-many.")
        };
    }

    public static OnDeleteAction ParseOnDeleteAction(string action)
    {
        return action.ToLowerInvariant().Replace("-", "").Replace("_", "") switch
        {
            "noaction" => OnDeleteAction.NoAction,
            "cascade" => OnDeleteAction.Cascade,
            "setnull" => OnDeleteAction.SetNull,
            "setdefault" => OnDeleteAction.SetDefault,
            "restrict" => OnDeleteAction.Restrict,
            // An unknown action used to read as no-action: a misspelt "cascades" declared a relation
            // that refuses the delete the caller asked it to cascade.
            _ => throw new ArgumentException(
                $"Unknown onDelete action '{action}'. Supported actions: no-action, cascade, set-null, set-default, restrict.")
        };
    }

    public static FilterOperator ParseFilterOperator(string op)
    {
        return op.ToLowerInvariant() switch
        {
            "eq" or "=" or "==" => FilterOperator.Equals,
            "neq" or "!=" or "<>" => FilterOperator.NotEquals,
            "gt" or ">" => FilterOperator.GreaterThan,
            "gte" or ">=" => FilterOperator.GreaterThanOrEquals,
            "lt" or "<" => FilterOperator.LessThan,
            "lte" or "<=" => FilterOperator.LessThanOrEquals,
            "like" => FilterOperator.Like,
            "ilike" => FilterOperator.ILike,
            "contains" => FilterOperator.Contains,
            "startswith" => FilterOperator.StartsWith,
            "endswith" => FilterOperator.EndsWith,
            "isnull" => FilterOperator.IsNull,
            "isnotnull" => FilterOperator.IsNotNull,
            "in" => FilterOperator.In,
            "notin" or "not-in" => FilterOperator.NotIn,
            "exists" => FilterOperator.Exists,
            "notexists" or "not-exists" => FilterOperator.NotExists,
            // An unknown operator used to fall back to Equals silently — the caller's typo became a
            // different query with no signal. Failing loudly is the contract boundary doing its job.
            _ => throw new ArgumentException(
                $"Unknown filter operator '{op}'. Supported operators: eq, neq, gt, gte, lt, lte, " +
                "like, ilike, contains, startswith, endswith, isnull, isnotnull, in, notin, exists, notexists.")
        };
    }
}

#endregion

#region View API Models

/// <summary>
/// Request to create a new view.
/// </summary>
public sealed record CreateViewApiRequest
{
    /// <summary>
    /// User-facing name for the view.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// The table, or the view, the view reads from.
    /// </summary>
    public required string BaseTable { get; init; }

    /// <summary>
    /// Columns to include in the view.
    /// </summary>
    public IReadOnlyList<ViewColumnApiSpec> Columns { get; init; } = [];

    /// <summary>
    /// Additional tables or views joined to it.
    /// </summary>
    public IReadOnlyList<ViewJoinApiSpec>? Joins { get; init; }

    /// <summary>
    /// Filter conditions applied to the view.
    /// </summary>
    public IReadOnlyList<ViewFilterApiSpec>? Filters { get; init; }

    /// <summary>
    /// Group by columns for aggregate views.
    /// </summary>
    public IReadOnlyList<string>? GroupBy { get; init; }

    /// <summary>
    /// Default ordering for view results.
    /// </summary>
    public IReadOnlyList<ViewOrderApiSpec>? OrderBy { get; init; }

    /// <summary>
    /// Maximum number of rows.
    /// </summary>
    public int? Limit { get; init; }

    /// <summary>
    /// Whether to include only distinct rows.
    /// </summary>
    public bool Distinct { get; init; }

    /// <summary>
    /// When true, create a materialized view.
    /// </summary>
    public bool Materialized { get; init; }

    /// <summary>
    /// Refresh policy for materialized views: OnDemand, Scheduled, or Incremental.
    /// </summary>
    public string? RefreshPolicy { get; init; }

    /// <summary>
    /// Cron expression for scheduled refresh.
    /// </summary>
    public string? RefreshSchedule { get; init; }

    /// <summary>
    /// Optional description or metadata.
    /// </summary>
    public string? Description { get; init; }
}

/// <summary>
/// Column specification for view definition.
/// </summary>
public sealed record ViewColumnApiSpec
{
    /// <summary>
    /// Source column reference (table.column or just column for base table).
    /// </summary>
    public string? Source { get; init; }

    /// <summary>
    /// Computed expression (e.g., "price * quantity").
    /// </summary>
    public string? Expression { get; init; }

    /// <summary>
    /// Output column alias (required).
    /// </summary>
    public required string Alias { get; init; }

    /// <summary>
    /// Data type of the output column.
    /// </summary>
    public string? DataType { get; init; }

    /// <summary>
    /// Aggregation function: Count, Sum, Avg, Min, Max, ArrayAgg, StringAgg, First, Last.
    /// </summary>
    public string? Aggregation { get; init; }
}

/// <summary>
/// Join specification for view definition.
/// </summary>
public sealed record ViewJoinApiSpec
{
    /// <summary>
    /// Table, or view, to join.
    /// </summary>
    public required string Table { get; init; }

    /// <summary>
    /// Alias for the joined table.
    /// </summary>
    public string? Alias { get; init; }

    /// <summary>
    /// Type of join: Inner, Left, Right, Full, Cross.
    /// </summary>
    public string JoinType { get; init; } = "Left";

    /// <summary>
    /// Join condition (e.g., "orders.customer_id = customers._id").
    /// </summary>
    public required string Condition { get; init; }
}

/// <summary>
/// Filter specification for view definition.
/// </summary>
public sealed record ViewFilterApiSpec
{
    /// <summary>
    /// Column or expression to filter on.
    /// </summary>
    public required string Field { get; init; }

    /// <summary>
    /// Comparison operator: eq, neq, gt, gte, lt, lte, like, ilike, in, notin, isnull, isnotnull, between, contains, startswith, endswith.
    /// </summary>
    public required string Operator { get; init; }

    /// <summary>
    /// Value to compare against.
    /// </summary>
    public object? Value { get; init; }

    /// <summary>
    /// Logical operator for combining with other filters: And, Or.
    /// </summary>
    public string LogicalOp { get; init; } = "And";
}

/// <summary>
/// Order specification for view definition.
/// </summary>
public sealed record ViewOrderApiSpec
{
    /// <summary>
    /// Column to order by.
    /// </summary>
    public required string Column { get; init; }

    /// <summary>
    /// Whether to order descending.
    /// </summary>
    public bool Descending { get; init; }

    /// <summary>
    /// Null ordering: First or Last.
    /// </summary>
    public string NullOrdering { get; init; } = "Last";
}

/// <summary>
/// Request to update a view.
/// </summary>
public sealed record UpdateViewApiRequest
{
    /// <summary>
    /// New name for the view.
    /// </summary>
    public string? Name { get; init; }

    /// <summary>
    /// Updated columns.
    /// </summary>
    public IReadOnlyList<ViewColumnApiSpec>? Columns { get; init; }

    /// <summary>
    /// Updated joins.
    /// </summary>
    public IReadOnlyList<ViewJoinApiSpec>? Joins { get; init; }

    /// <summary>
    /// Updated filters.
    /// </summary>
    public IReadOnlyList<ViewFilterApiSpec>? Filters { get; init; }

    /// <summary>
    /// Updated group by columns.
    /// </summary>
    public IReadOnlyList<string>? GroupBy { get; init; }

    /// <summary>
    /// Updated ordering.
    /// </summary>
    public IReadOnlyList<ViewOrderApiSpec>? OrderBy { get; init; }

    /// <summary>
    /// Updated limit.
    /// </summary>
    public int? Limit { get; init; }

    /// <summary>
    /// Updated distinct setting.
    /// </summary>
    public bool? Distinct { get; init; }

    /// <summary>
    /// Updated refresh policy.
    /// </summary>
    public string? RefreshPolicy { get; init; }

    /// <summary>
    /// Updated refresh schedule.
    /// </summary>
    public string? RefreshSchedule { get; init; }

    /// <summary>
    /// Updated description.
    /// </summary>
    public string? Description { get; init; }
}

/// <summary>
/// View API response.
/// </summary>
public sealed record ViewApiResponse
{
    public Guid Id { get; init; }
    public required string Name { get; init; }
    public required string BaseTable { get; init; }
    public IReadOnlyList<ViewColumnApiResponse> Columns { get; init; } = [];
    public IReadOnlyList<ViewJoinApiSpec>? Joins { get; init; }
    public IReadOnlyList<ViewFilterApiSpec>? Filters { get; init; }
    public IReadOnlyList<string>? GroupBy { get; init; }
    public IReadOnlyList<ViewOrderApiSpec>? OrderBy { get; init; }
    public int? Limit { get; init; }
    public bool Distinct { get; init; }
    public bool IsMaterialized { get; init; }
    public string? RefreshPolicy { get; init; }
    public string? RefreshSchedule { get; init; }
    public DateTimeOffset? LastRefreshedAt { get; init; }
    public bool IsStale { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }

    public static ViewApiResponse FromMetadata(ViewMetadata view)
    {
        return new ViewApiResponse
        {
            Id = view.ViewId,
            Name = view.LogicalName,
            BaseTable = view.Definition.BaseTable,
            Columns = view.Columns.Select(c => new ViewColumnApiResponse
            {
                Name = c.LogicalName,
                DataType = c.DataType.ToString(),
                IsComputed = c.IsComputed,
                Expression = c.Expression
            }).ToList(),
            Joins = view.Definition.Joins.Select(j => new ViewJoinApiSpec
            {
                Table = j.Table,
                Alias = j.Alias,
                JoinType = j.JoinType.ToString(),
                Condition = j.Condition
            }).ToList(),
            Filters = view.Definition.Filters.Select(f => new ViewFilterApiSpec
            {
                Field = f.Field,
                Operator = f.Operator.ToString(),
                Value = f.Value,
                LogicalOp = f.LogicalOp.ToString()
            }).ToList(),
            GroupBy = view.Definition.GroupBy.ToList(),
            OrderBy = view.Definition.OrderBy.Select(o => new ViewOrderApiSpec
            {
                Column = o.Column,
                Descending = o.Descending,
                NullOrdering = o.NullOrdering.ToString()
            }).ToList(),
            Limit = view.Definition.Limit,
            Distinct = view.Definition.Distinct,
            IsMaterialized = view.IsMaterialized,
            RefreshPolicy = view.RefreshPolicy.ToString(),
            RefreshSchedule = view.RefreshSchedule,
            LastRefreshedAt = view.LastRefreshedAt,
            IsStale = view.IsStale,
            CreatedAt = view.CreatedAt,
            UpdatedAt = view.UpdatedAt
        };
    }
}

/// <summary>
/// View column API response.
/// </summary>
public sealed record ViewColumnApiResponse
{
    public required string Name { get; init; }
    public required string DataType { get; init; }
    public bool IsComputed { get; init; }
    public string? Expression { get; init; }
}

/// <summary>
/// Query parameters for view data endpoint.
/// </summary>
public sealed record ViewQueryApiParameters
{
    /// <summary>
    /// Comma-separated list of columns to select.
    /// </summary>
    public string? Select { get; init; }

    /// <summary>
    /// Filter conditions, one <c>column:op:value</c> per repeated <c>filter</c> parameter; all apply — the
    /// same language as a table read.
    /// </summary>
    public string[]? Filter { get; init; }

    /// <summary>
    /// Order by columns (column:asc or column:desc).
    /// </summary>
    public string? OrderBy { get; init; }

    /// <summary>
    /// Number of rows to skip.
    /// </summary>
    public int? Skip { get; init; }

    /// <summary>
    /// Number of rows to take (default: 50, max: 1000). A larger number is refused, not cut.
    /// </summary>
    public int? Take { get; init; }
}

/// <summary>
/// View query result API response.
/// </summary>
public sealed record ViewQueryApiResponse
{
    public required IReadOnlyList<IDictionary<string, object?>> Data { get; init; }
    public long TotalCount { get; init; }
    public bool HasMore { get; init; }
}

#endregion
