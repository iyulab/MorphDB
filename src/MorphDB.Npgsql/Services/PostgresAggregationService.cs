using System.Diagnostics;
using Dapper;
using MorphDB.Core.Abstractions;
using MorphDB.Core.Exceptions;
using MorphDB.Core.Infrastructure;
using MorphDB.Core.Models;
using MorphDB.Npgsql.Infrastructure;
using MorphDB.Npgsql.Query;
using MorphDB.Npgsql.Repositories;
using SqlKata.Compilers;
using SqlKataQuery = SqlKata.Query;

namespace MorphDB.Npgsql.Services;

/// <summary>
/// PostgreSQL implementation of IAggregationService.
/// Provides server-side aggregation queries with GROUP BY support.
/// </summary>
public sealed class PostgresAggregationService : IAggregationService
{
    private readonly MorphConnectionFactory _connections;
    private readonly IMetadataRepository _metadataRepository;
    private readonly ILookupResolver? _lookupResolver;
    private readonly IRollupResolver? _rollupResolver;
    private readonly IFormulaResolver? _formulaResolver;
    private readonly PostgresCompiler _compiler;

    /// <summary>
    /// Creates a new PostgresAggregationService. The resolvers compute the table's lookup, rollup
    /// and formula columns, so an aggregation can group, filter and aggregate by them as by any
    /// other column (see <see cref="TableSource"/>).
    /// </summary>
    public PostgresAggregationService(
        MorphConnectionFactory connections,
        IMetadataRepository metadataRepository,
        ILookupResolver? lookupResolver = null,
        IRollupResolver? rollupResolver = null,
        IFormulaResolver? formulaResolver = null)
    {
        _lookupResolver = lookupResolver;
        _rollupResolver = rollupResolver;
        _formulaResolver = formulaResolver;
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _metadataRepository = metadataRepository ?? throw new ArgumentNullException(nameof(metadataRepository));
        _compiler = new PostgresCompiler();
    }

    /// <inheritdoc />
    public async Task<AggregationResult> AggregateAsync(
        Guid projectId,
        string tableName,
        AggregationRequest request,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        // Get table metadata with columns
        var table = await _metadataRepository.GetTableByNameAsync(projectId, tableName, includeColumns: true, cancellationToken)
            ?? throw new TableNotFoundException(tableName);

        var source = await TableSource.CreateAsync(
            projectId, table, alias: null, _lookupResolver, _rollupResolver, _formulaResolver, cancellationToken);

        // The related tables an exists condition reads, named once so the statement builds without waiting.
        var related = await RelatedRowsSql.ResolveAsync(
            (request.Filter ?? []).Where(f => f.Operator.TakesRelatedRows()).Select(f => f.Value),
            async (name, ct) => await _metadataRepository.GetTableByNameAsync(projectId, name, includeColumns: true, ct)
                ?? throw new TableNotFoundException(name),
            cancellationToken);

        // Build the aggregation query
        var query = BuildAggregationQuery(source, request, related);

        // Compile and execute
        var compiled = _compiler.Compile(query);

        await using var lease = await _connections.LeaseAsync(cancellationToken);

        var connection = lease.Connection;
        var results = await connection.QueryAsync<dynamic>(
            new CommandDefinition(compiled.Sql, compiled.NamedBindings, cancellationToken: cancellationToken));

        // Map results to logical names
        var data = results
            .Select(row => (IDictionary<string, object?>)MapToLogicalDictionary(row, request))
            .ToList();

        stopwatch.Stop();

        // Calculate total groups if limit/offset is applied
        long? totalGroups = null;
        if (request.Limit.HasValue || request.Offset.HasValue)
        {
            totalGroups = await CountGroupsAsync(source, request, related, cancellationToken);
        }

        return new AggregationResult
        {
            Data = data,
            TotalGroups = totalGroups,
            Metadata = new AggregationMetadata
            {
                RowsScanned = data.Count,
                ExecutionTimeMs = stopwatch.Elapsed.TotalMilliseconds
            }
        };
    }

    private SqlKataQuery BuildAggregationQuery(TableSource source, AggregationRequest request, IReadOnlyDictionary<string, TableMetadata> related)
    {
        var query = new SqlKataQuery();
        source.ApplyFrom(query);

        // Add GROUP BY columns to SELECT
        foreach (var groupColumn in request.GroupBy)
        {
            query.SelectRaw($"{source.Quoted(_compiler, groupColumn)} AS {_compiler.Wrap(groupColumn)}");
        }

        // Add aggregation columns to SELECT
        foreach (var agg in request.Aggregations)
        {
            var aggSql = BuildAggregationSql(source, agg);
            query.SelectRaw($"{aggSql} AS {agg.Alias}");
        }

        // Add WHERE conditions
        if (request.Filter is { Count: > 0 })
        {
            ApplyFilterConditions(query, source, request.Filter, related);
        }

        // Add GROUP BY
        foreach (var groupColumn in request.GroupBy)
        {
            query.GroupBy(source.Column(groupColumn));
        }

        // Add HAVING conditions
        if (request.Having is { Count: > 0 })
        {
            ApplyHavingConditions(query, source, request);
        }

        // Add ORDER BY
        if (request.OrderBy is { Count: > 0 })
        {
            ApplyOrderBy(query, source, request);
        }

        // Add LIMIT/OFFSET
        if (request.Limit.HasValue)
        {
            query.Limit(request.Limit.Value);
        }

        if (request.Offset.HasValue)
        {
            query.Offset(request.Offset.Value);
        }

        return query;
    }

    private string BuildAggregationSql(TableSource source, AggregationColumn agg)
    {
        if (agg.Limit is not null && agg.Function != AggregateFunction.ArrayAgg)
        {
            throw new ArgumentException($"Aggregation '{agg.Alias}': a limit applies to arrayAgg only, not to {agg.Function}.");
        }

        if (agg.OrderBy is not null && agg.Function != AggregateFunction.ArrayAgg)
        {
            throw new ArgumentException($"Aggregation '{agg.Alias}': an order applies to arrayAgg only, not to {agg.Function}.");
        }

        if (agg.OrderBy is not null && agg.Distinct)
        {
            throw new ArgumentException($"Aggregation '{agg.Alias}': a distinct arrayAgg is ordered by the values it keeps; it takes no other order.");
        }

        if (agg.Limit is <= 0)
        {
            throw new ArgumentException($"Aggregation '{agg.Alias}': the limit must be positive, not {agg.Limit}.");
        }

        if (agg.Function == AggregateFunction.ArrayAgg && agg.Column is null)
        {
            throw new ArgumentException($"Aggregation '{agg.Alias}': arrayAgg needs the column whose values it collects.");
        }

        var columnExpr = "*";

        if (agg.Column is not null)
        {
            var column = source.Quoted(_compiler, agg.Column);
            columnExpr = agg.Distinct ? $"DISTINCT {column}" : column;
        }

        return agg.Function switch
        {
            AggregateFunction.Count => $"COUNT({columnExpr})",
            AggregateFunction.CountDistinct => $"COUNT(DISTINCT {columnExpr})",
            AggregateFunction.Sum => $"SUM({columnExpr})",
            AggregateFunction.Avg => $"AVG({columnExpr})",
            AggregateFunction.Min => $"MIN({columnExpr})",
            AggregateFunction.Max => $"MAX({columnExpr})",
            AggregateFunction.ArrayAgg => BuildArrayAggSql(columnExpr, OrderTerms(source, agg), agg.Limit),
            _ => throw new ArgumentException($"Unsupported aggregate function: {agg.Function}")
        };
    }

    /// <summary>
    /// The group's values in the declared order (ascending by the collected column itself unless an
    /// order is named), so the same group yields the same array — and the same first values under a
    /// limit, which is a slice of the ordered array. An order names as many columns as it takes to
    /// leave no tie the caller cares about to the server. <c>DISTINCT</c> rides in front of the column
    /// expression already, and PostgreSQL accepts it there because the ordering is by that same
    /// expression.
    /// </summary>
    private static string BuildArrayAggSql(string columnExpr, string? orderTerms, int? limit)
    {
        var orderBy = orderTerms
            ?? (columnExpr.StartsWith("DISTINCT ", StringComparison.Ordinal) ? columnExpr["DISTINCT ".Length..] : columnExpr);
        var aggregate = $"ARRAY_AGG({columnExpr} ORDER BY {orderBy})";
        // The slice's brackets are escaped: SqlKata reads [..] in a raw expression as a quoted identifier.
        return limit is { } n ? $@"({aggregate})\[1:{n.ToString(System.Globalization.CultureInfo.InvariantCulture)}\]" : aggregate;
    }

    /// <summary>
    /// An arrayAgg's order as <c>ORDER BY</c> terms: comma-separated <c>column [asc|desc]</c>, the
    /// grammar every declared order takes (<see cref="DeclaredOrder"/>), each column resolved through
    /// the read's source so a computed column orders as it reads. Parsed, never pasted.
    /// </summary>
    private string? OrderTerms(TableSource source, AggregationColumn agg)
    {
        if (agg.OrderBy is null)
        {
            return null;
        }

        if (DeclaredOrder.SyntaxErrors(agg.OrderBy).FirstOrDefault() is { } error)
        {
            throw new ArgumentException($"Aggregation '{agg.Alias}': {error}");
        }

        return string.Join(", ", agg.OrderBy.Split(',').Select(term =>
        {
            var parts = term.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var descending = parts.Length == 2 && parts[1].Equals("desc", StringComparison.OrdinalIgnoreCase);
            return $"{source.Quoted(_compiler, parts[0])}{(descending ? " DESC" : " ASC")}";
        }));
    }

    private void ApplyFilterConditions(
        SqlKataQuery query, TableSource source, IReadOnlyList<FilterCondition> filters, IReadOnlyDictionary<string, TableMetadata> related)
    {
        foreach (var filter in filters)
        {
            if (filter.Operator.TakesRelatedRows())
            {
                var exists = RelatedRowsSql.Build(filter.Column, filter.Value, source.Column(filter.Column), related, ApplyFilter);
                if (filter.Operator == FilterOperator.Exists)
                    query.WhereExists(exists);
                else
                    query.WhereNotExists(exists);
                continue;
            }

            ApplyFilter(query, source.Column(filter.Column), filter.Operator, source.ValueOf(filter.Column, filter.Operator, filter.Value));
        }
    }

    private void ApplyFilter(SqlKataQuery query, string column, FilterOperator op, object? value)
    {
        switch (op)
        {
            case FilterOperator.Equals:
                query.Where(column, value);
                break;
            case FilterOperator.NotEquals:
                query.WhereNot(column, value);
                break;
            case FilterOperator.GreaterThan:
                query.Where(column, ">", value);
                break;
            case FilterOperator.GreaterThanOrEquals:
                query.Where(column, ">=", value);
                break;
            case FilterOperator.LessThan:
                query.Where(column, "<", value);
                break;
            case FilterOperator.LessThanOrEquals:
                query.Where(column, "<=", value);
                break;
            case FilterOperator.Like:
                query.WhereLike(column, value?.ToString() ?? "");
                break;
            case FilterOperator.ILike:
                query.WhereRaw($"LOWER({_compiler.Wrap(column)}) LIKE LOWER(?)", value?.ToString() ?? "");
                break;
            case FilterOperator.Contains:
                query.WhereLike(column, LikePattern.Contains(value));
                break;
            case FilterOperator.StartsWith:
                query.WhereLike(column, LikePattern.StartsWith(value));
                break;
            case FilterOperator.EndsWith:
                query.WhereLike(column, LikePattern.EndsWith(value));
                break;
            case FilterOperator.In:
                query.WhereIn(column, ListOf(op, value));
                break;
            case FilterOperator.NotIn:
                query.WhereNotIn(column, ListOf(op, value));
                break;
            case FilterOperator.IsNull:
                query.WhereNull(column);
                break;
            case FilterOperator.IsNotNull:
                query.WhereNotNull(column);
                break;
            case FilterOperator.Between:
                var range = ListOf(op, value);
                query.WhereBetween(column, range[0], range.Length == 2 ? range[1] : throw new ArgumentException("between takes two values."));
                break;
            default:
                throw new ArgumentException($"Unsupported filter operator: {op}");
        }
    }

    /// <summary>A list operator's values. The condition is read before it is applied, so what is not a list is a defect here, never a condition to skip.</summary>
    private static object[] ListOf(FilterOperator op, object? value) =>
        value as object[] ?? throw new ArgumentException($"The values of {op} are a list.");

    private void ApplyHavingConditions(SqlKataQuery query, TableSource source, AggregationRequest request)
    {
        foreach (var having in request.Having!)
        {
            // Find the aggregation that matches this alias
            var agg = request.Aggregations.FirstOrDefault(a => a.Alias == having.Alias);
            if (agg is null)
            {
                throw new ArgumentException($"Having condition references unknown aggregation alias: {having.Alias}");
            }

            var op = having.Operator switch
            {
                FilterOperator.Equals => "=",
                FilterOperator.NotEquals => "!=",
                FilterOperator.GreaterThan => ">",
                FilterOperator.GreaterThanOrEquals => ">=",
                FilterOperator.LessThan => "<",
                FilterOperator.LessThanOrEquals => "<=",
                _ => throw new ArgumentException($"Unsupported having operator: {having.Operator}")
            };

            // Use the full aggregate expression, not the alias (PostgreSQL doesn't allow aliases in HAVING)
            var aggSql = BuildAggregationSql(source, agg);
            query.HavingRaw($"{aggSql} {op} ?", HavingValue(source, agg, having));
        }
    }

    /// <summary>
    /// A having value read as what its aggregate is: a min or a max compares as its column does, a count, a sum and an
    /// average as a number — written as text or not. A value that is not one is the caller's mistake, said before the
    /// statement is sent.
    /// </summary>
    private static object HavingValue(TableSource source, AggregationColumn agg, HavingCondition having) => agg.Function switch
    {
        AggregateFunction.ArrayAgg => throw new ArgumentException(
            $"Having condition on '{having.Alias}': arrayAgg collects a list, which a having condition does not compare."),
        AggregateFunction.Min or AggregateFunction.Max when agg.Column is not null
            => source.ValueOf(agg.Column, having.Operator, having.Value)
                ?? throw new ValidationException(having.Alias, $"The having condition on '{having.Alias}' compares with a value, and none was given."),
        _ => having.Value switch
        {
            byte or short or int or long or float or double or decimal => having.Value,
            string text when ExactNumber.TryParse(text, out var number) => number,
            _ => throw new ValidationException(having.Alias, $"'{having.Value}' is not a number the having condition on '{having.Alias}' can compare with."),
        },
    };

    private static void ApplyOrderBy(SqlKataQuery query, TableSource source, AggregationRequest request)
    {
        foreach (var orderBy in request.OrderBy!)
        {
            // Check if ordering by an aggregation alias
            var isAggAlias = request.Aggregations.Any(a => a.Alias == orderBy.Column);

            if (isAggAlias)
            {
                // Order by aggregation alias
                if (orderBy.Descending)
                    query.OrderByRaw($"{orderBy.Column} DESC");
                else
                    query.OrderByRaw($"{orderBy.Column} ASC");
            }
            else
            {
                // Order by GROUP BY column
                var physicalColumn = source.Column(orderBy.Column);

                if (orderBy.Descending)
                    query.OrderByDesc(physicalColumn);
                else
                    query.OrderBy(physicalColumn);
            }
        }
    }

    private async Task<long> CountGroupsAsync(
        TableSource source,
        AggregationRequest request,
        IReadOnlyDictionary<string, TableMetadata> related,
        CancellationToken cancellationToken)
    {
        // Build a count query for total groups
        var subQuery = new SqlKataQuery();
        source.ApplyFrom(subQuery);

        // Add WHERE conditions
        if (request.Filter is { Count: > 0 })
        {
            ApplyFilterConditions(subQuery, source, request.Filter, related);
        }

        // Add GROUP BY
        foreach (var groupColumn in request.GroupBy)
        {
            subQuery.GroupBy(source.Column(groupColumn));
            subQuery.Select(source.Column(groupColumn));
        }

        // The groups a having condition drops are not among those the read pages over.
        if (request.Having is { Count: > 0 })
        {
            ApplyHavingConditions(subQuery, source, request);
        }

        if (request.GroupBy.Count == 0)
        {
            // One row of aggregates over everything that matched -- unless a having condition drops it.
            if (request.Having is not { Count: > 0 })
            {
                return 1;
            }

            subQuery.SelectRaw("1");
        }

        // Wrap in count query
        var subQueryCompiled = _compiler.Compile(subQuery);
        var countQuery = new SqlKataQuery().FromRaw($"({subQueryCompiled.Sql}) AS grouped", subQueryCompiled.Bindings.ToArray());
        countQuery.AsCount();

        var compiled = _compiler.Compile(countQuery);

        await using var lease = await _connections.LeaseAsync(cancellationToken);

        var connection = lease.Connection;
        return await connection.ExecuteScalarAsync<long>(
            new CommandDefinition(compiled.Sql, compiled.NamedBindings, cancellationToken: cancellationToken));
    }

    private static Dictionary<string, object?> MapToLogicalDictionary(
        dynamic row,
        AggregationRequest request)
    {
        var result = new Dictionary<string, object?>();
        var rowDict = (IDictionary<string, object?>)row;

        // Map GROUP BY columns
        foreach (var groupColumn in request.GroupBy)
        {
            if (rowDict.TryGetValue(groupColumn, out var value))
            {
                result[groupColumn] = value;
            }
        }

        // Map aggregation results
        foreach (var agg in request.Aggregations)
        {
            if (rowDict.TryGetValue(agg.Alias, out var value))
            {
                result[agg.Alias] = value;
            }
        }

        return result;
    }
}
