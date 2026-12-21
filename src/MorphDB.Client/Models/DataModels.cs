using System.Diagnostics.CodeAnalysis;

namespace MorphDB.Client.Models;

/// <summary>
/// Query request with filtering, sorting, and pagination options.
/// </summary>
public sealed class QueryRequest
{
    /// <summary>
    /// Columns to select. If empty, all columns are returned.
    /// </summary>
    public IReadOnlyList<string> Select { get; init; } = [];

    /// <summary>
    /// Filter conditions, all of which apply.
    /// </summary>
    public IReadOnlyList<Filter> Filters { get; init; } = [];

    /// <summary>
    /// A filter tree — conditions combined in <c>and</c> / <c>or</c> groups, nested as deep as needed — applied
    /// together with <see cref="Filters"/>. When it is set the query is sent as a body
    /// (<c>POST /api/data/{table}/query</c>), since a query string can only say «all of these».
    /// </summary>
    public FilterNode? Where { get; init; }

    /// <summary>
    /// Ordering specifications.
    /// </summary>
    public IReadOnlyList<OrderBy> OrderBy { get; init; } = [];

    /// <summary>
    /// Page number (1-based).
    /// </summary>
    public int Page { get; init; } = 1;

    /// <summary>
    /// Page size. Default is 50.
    /// </summary>
    public int PageSize { get; init; } = 50;

    /// <summary>
    /// Rows to skip before the first one returned, instead of <see cref="Page"/> — a slice that does not
    /// start on a page boundary. The server refuses it beside a page other than 1. Needs a 0.16.0 server.
    /// </summary>
    public int? Offset { get; init; }

    /// <summary>
    /// On a table created with soft delete, also return the rows a delete has marked. Default
    /// <c>false</c>: a query sees the rows that exist. Needs a server that reads <c>includeDeleted</c>
    /// (the release after 0.20.0); an earlier one ignores it.
    /// </summary>
    public bool IncludeDeleted { get; init; }

    /// <summary>
    /// Count the rows the query matches (<see cref="PaginationInfo.TotalCount"/>). Default <c>false</c>:
    /// the server does not count — a second statement over every matching row — and
    /// <see cref="PaginationInfo.HasNext"/> still says whether more rows follow. Needs a 0.28.0 server;
    /// an earlier one always counts.
    /// </summary>
    public bool Count { get; init; }
}

/// <summary>
/// Filter condition for queries.
/// </summary>
public sealed class Filter
{
    /// <summary>
    /// Column name.
    /// </summary>
    public required string Column { get; init; }

    /// <summary>
    /// Comparison operator.
    /// </summary>
    public required FilterOperator Operator { get; init; }

    /// <summary>
    /// Value to compare against.
    /// </summary>
    public object? Value { get; init; }

    /// <summary>
    /// Creates a new filter.
    /// </summary>
    public Filter() { }

    /// <summary>
    /// Creates a new filter with the specified parameters.
    /// </summary>
    [SetsRequiredMembers]
    public Filter(string column, FilterOperator op, object? value)
    {
        Column = column;
        Operator = op;
        Value = value;
    }
}

/// <summary>
/// Filter operators.
/// </summary>
public enum FilterOperator
{
    /// <summary>Equal to.</summary>
    Equal,

    /// <summary>Not equal to.</summary>
    NotEqual,

    /// <summary>Greater than.</summary>
    GreaterThan,

    /// <summary>Greater than or equal to.</summary>
    GreaterThanOrEqual,

    /// <summary>Less than.</summary>
    LessThan,

    /// <summary>Less than or equal to.</summary>
    LessThanOrEqual,

    /// <summary>Contains substring (case-insensitive).</summary>
    Contains,

    /// <summary>Starts with substring (case-insensitive).</summary>
    StartsWith,

    /// <summary>Ends with substring (case-insensitive).</summary>
    EndsWith,

    /// <summary>Is null.</summary>
    IsNull,

    /// <summary>Is not null.</summary>
    IsNotNull,

    /// <summary>In list.</summary>
    In,

    /// <summary>Not in list.</summary>
    NotIn,

    /// <summary>
    /// Has a related row: a row of another table whose column holds this row's value of the filter's column,
    /// and that the related conditions keep. The value is a <see cref="RelatedRows"/>.
    /// </summary>
    Exists,

    /// <summary>
    /// Has no related row the related conditions keep — with no related conditions, no related row at all.
    /// The value is a <see cref="RelatedRows"/>.
    /// </summary>
    NotExists
}

/// <summary>
/// The value of an <see cref="FilterOperator.Exists"/> or <see cref="FilterOperator.NotExists"/> filter: the rows of <paramref name="Table"/> whose
/// <paramref name="Column"/> holds the filtered row's value, kept by every one of <paramref name="Where"/>.
/// </summary>
/// <param name="Table">The related table.</param>
/// <param name="Column">The related table's column that holds the filtered row's value.</param>
/// <param name="Where">Conditions on the related rows' stored columns; none asks about any related row.</param>
public sealed record RelatedRows(string Table, string Column, IReadOnlyList<Filter> Where);

/// <summary>
/// Ordering specification.
/// </summary>
public sealed class OrderBy
{
    /// <summary>
    /// Column name.
    /// </summary>
    public required string Column { get; init; }

    /// <summary>
    /// Sort direction (true for ascending, false for descending).
    /// </summary>
    public bool Ascending { get; init; } = true;

    /// <summary>
    /// Creates a new order by specification.
    /// </summary>
    public OrderBy() { }

    /// <summary>
    /// Creates a new order by specification with the specified parameters.
    /// </summary>
    [SetsRequiredMembers]
    public OrderBy(string column, bool ascending = true)
    {
        Column = column;
        Ascending = ascending;
    }
}

/// <summary>
/// Paged response wrapper.
/// </summary>
/// <typeparam name="T">Type of items.</typeparam>
public sealed class PagedResponse<T>
{
    /// <summary>
    /// Data items.
    /// </summary>
    public IReadOnlyList<T> Data { get; init; } = [];

    /// <summary>
    /// Pagination information.
    /// </summary>
    public required PaginationInfo Pagination { get; init; }
}

/// <summary>
/// Pagination information.
/// </summary>
public sealed class PaginationInfo
{
    /// <summary>
    /// Current page number.
    /// </summary>
    public int Page { get; init; }

    /// <summary>
    /// Page size.
    /// </summary>
    public int PageSize { get; init; }

    /// <summary>
    /// The rows skipped, when the query asked by offset; null when it asked by page.
    /// </summary>
    public int? Offset { get; init; }

    /// <summary>
    /// The rows the query matches, when it asked for the count (<see cref="QueryRequest.Count"/>); null otherwise.
    /// </summary>
    public long? TotalCount { get; init; }

    /// <summary>
    /// The pages <see cref="TotalCount"/> fills; null when the query was not counted.
    /// </summary>
    public int? TotalPages { get; init; }

    /// <summary>
    /// Whether rows follow this page — answered with or without a count.
    /// </summary>
    public bool HasNext { get; init; }

    /// <summary>
    /// Whether rows precede this page.
    /// </summary>
    public bool HasPrevious { get; init; }
}

/// <summary>
/// Data record response.
/// </summary>
public sealed class DataRecord
{
    /// <summary>
    /// Record ID.
    /// </summary>
    public Guid Id { get; init; }

    /// <summary>
    /// Record data as key-value pairs.
    /// </summary>
    public IDictionary<string, object?> Data { get; init; } = new Dictionary<string, object?>();

    /// <summary>
    /// Creation timestamp.
    /// </summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>
    /// Last update timestamp.
    /// </summary>
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>
    /// The row's version (<c>_version</c>), or null when the table keeps none or the read left the column out.
    /// It is the number an update or delete names (<c>expectedVersion</c>) to write only if the row is still at it.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public long? Version =>
        Data.TryGetValue("_version", out var value) && value is not null
        && long.TryParse(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var version)
            ? version
            : null;
}

/// <summary>
/// The operation kinds a batch entry can carry.
/// </summary>
public static class BatchMethod
{
    public const string Insert = "INSERT";
    public const string Update = "UPDATE";
    public const string Delete = "DELETE";
    public const string Upsert = "UPSERT";
}

/// <summary>
/// A batch of data operations. Operations run in order and each carries its own table, so one
/// batch may span tables.
/// </summary>
public sealed class BatchRequest
{
    /// <summary>
    /// Operations to execute, in order.
    /// </summary>
    public IReadOnlyList<BatchOperation> Operations { get; init; } = [];
}

/// <summary>
/// A single operation within a <see cref="BatchRequest"/>.
/// </summary>
public sealed class BatchOperation
{
    /// <summary>
    /// One of the <see cref="BatchMethod"/> values.
    /// </summary>
    public required string Method { get; init; }

    /// <summary>
    /// Table the operation applies to.
    /// </summary>
    public required string Table { get; init; }

    /// <summary>
    /// Target record, for UPDATE and DELETE.
    /// </summary>
    public Guid? Id { get; init; }

    /// <summary>
    /// Record payload, for INSERT, UPDATE, and UPSERT.
    /// </summary>
    public IDictionary<string, object?>? Data { get; init; }

    /// <summary>
    /// Columns identifying an existing row, for UPSERT.
    /// </summary>
    public IReadOnlyList<string>? KeyColumns { get; init; }
}

/// <summary>
/// Per-operation outcomes of a batch. Operations are reported individually, so a partial failure is
/// visible rather than collapsed into one status.
/// </summary>
public sealed class BatchResponse
{
    /// <summary>
    /// One result per operation, in request order.
    /// </summary>
    public IReadOnlyList<BatchOperationResult> Results { get; init; } = [];

    /// <summary>
    /// Number of operations that succeeded.
    /// </summary>
    public int SuccessCount { get; init; }

    /// <summary>
    /// Number of operations that failed.
    /// </summary>
    public int FailureCount { get; init; }
}

/// <summary>
/// Outcome of one operation in a batch.
/// </summary>
public sealed class BatchOperationResult
{
    /// <summary>
    /// Position of the operation in the request.
    /// </summary>
    public int Index { get; init; }

    /// <summary>
    /// Whether the operation succeeded.
    /// </summary>
    public bool Success { get; init; }

    /// <summary>
    /// Identifying data for the affected record — for inserts, the generated <c>_id</c>.
    /// </summary>
    public IDictionary<string, object?>? Data { get; init; }

    /// <summary>
    /// Failure reason, when <see cref="Success"/> is false.
    /// </summary>
    public string? Error { get; init; }

    /// <summary>
    /// Rows the operation affected.
    /// </summary>
    public int? AffectedRows { get; init; }
}

/// <summary>What a replace did (mirrors the server's <c>ReplaceResponse</c>).</summary>
public sealed class ReplaceResult
{
    /// <summary>Rows removed, each once however many groups selected it.</summary>
    public int Removed { get; init; }

    /// <summary>Records inserted.</summary>
    public int Inserted { get; init; }
}

/// <summary>
/// What seeding did (mirrors the server's <c>SeedResponse</c>).
/// </summary>
public sealed class SeedResult
{
    /// <summary>How many records were sent.</summary>
    public int TotalRecords { get; init; }

    /// <summary>How many were inserted as new rows.</summary>
    public int Inserted { get; init; }

    /// <summary>How many updated a row whose key columns matched.</summary>
    public int Updated { get; init; }

    /// <summary>The records that could not be written, by their position in the request.</summary>
    public IReadOnlyList<SeedError> Errors { get; init; } = [];
}

/// <summary>
/// A record seeding could not write (mirrors the server's <c>SeedError</c>).
/// </summary>
public sealed class SeedError
{
    /// <summary>The record's position in the request.</summary>
    public int Index { get; init; }

    /// <summary>Why it was not written.</summary>
    public string? Message { get; init; }
}

/// <summary>
/// A node of a filter tree: one <see cref="Filter"/> (<see cref="FilterCondition"/>) or a group of nodes that
/// all, or any, must hold (<see cref="FilterGroup"/>). A <see cref="Filter"/> converts to a node, so a tree is
/// written <c>FilterGroup.Or(new Filter { … }, FilterGroup.And(…))</c>.
/// </summary>
public abstract class FilterNode
{
    private protected FilterNode()
    {
    }

    /// <summary>The condition as a node of a tree.</summary>
    public static implicit operator FilterNode(Filter filter) => new FilterCondition(filter);
}

/// <summary>
/// One condition in a filter tree.
/// </summary>
public sealed class FilterCondition(Filter filter) : FilterNode
{
    /// <summary>The condition.</summary>
    public Filter Filter { get; } = filter ?? throw new ArgumentNullException(nameof(filter));
}

/// <summary>
/// Nodes combined by <see cref="FilterLogic.And"/> (all hold) or <see cref="FilterLogic.Or"/> (any holds).
/// </summary>
public sealed class FilterGroup : FilterNode
{
    /// <summary>A group of the nodes, combined by <paramref name="logic"/>.</summary>
    /// <exception cref="ArgumentException">The group has no node.</exception>
    public FilterGroup(FilterLogic logic, IReadOnlyList<FilterNode> filters)
    {
        ArgumentNullException.ThrowIfNull(filters);
        if (filters.Count == 0)
        {
            throw new ArgumentException("A filter group combines at least one node.", nameof(filters));
        }

        Logic = logic;
        Filters = filters;
    }

    /// <summary>How the nodes combine.</summary>
    public FilterLogic Logic { get; }

    /// <summary>The combined nodes, in order.</summary>
    public IReadOnlyList<FilterNode> Filters { get; }

    /// <summary>All of <paramref name="filters"/> hold.</summary>
    public static FilterGroup And(params FilterNode[] filters) => new(FilterLogic.And, filters);

    /// <summary>Any of <paramref name="filters"/> holds.</summary>
    public static FilterGroup Or(params FilterNode[] filters) => new(FilterLogic.Or, filters);
}

/// <summary>How a <see cref="FilterGroup"/> combines its nodes.</summary>
public enum FilterLogic
{
    /// <summary>Every node holds.</summary>
    And,

    /// <summary>At least one node holds.</summary>
    Or,
}
