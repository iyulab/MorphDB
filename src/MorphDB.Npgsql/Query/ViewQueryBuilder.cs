using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MorphDB.Core.Abstractions;
using MorphDB.Core.Exceptions;
using MorphDB.Core.Models;
using MorphDB.Npgsql.Ddl;
using MorphDB.Npgsql.Infrastructure;
using MorphDB.Npgsql.Repositories;

namespace MorphDB.Npgsql.Query;

/// <summary>
/// Builds SQL SELECT statements from view definitions.
/// Handles logical-to-physical name translation for views.
/// </summary>
public sealed class ViewQueryBuilder
{
    private readonly IMetadataRepository _metadataRepository;
    private readonly Guid _projectId;
    private readonly IViewMetadataRepository _viewRepository;
    private readonly HashSet<string> _views;
    private readonly Dictionary<string, ViewSource> _sources = new(StringComparer.Ordinal);

    /// <param name="metadataRepository">Where the tables are read from.</param>
    /// <param name="viewRepository">Where the views are read from.</param>
    /// <param name="projectId">The project whose tables and views a name is looked for among.</param>
    /// <param name="views">
    /// The names the view already reads views by (<see cref="ViewDefinition.Views"/>), when it is being changed. They stay
    /// views; any other name is a table's, or a view's where no table has it.
    /// </param>
    public ViewQueryBuilder(
        IMetadataRepository metadataRepository, IViewMetadataRepository viewRepository, Guid projectId, IEnumerable<string>? views = null)
    {
        _metadataRepository = metadataRepository;
        _viewRepository = viewRepository;
        _projectId = projectId;
        _views = new(views ?? [], StringComparer.Ordinal);
    }

    /// <summary>
    /// The definition as it is stored: with the names that stand for views, the type of each column taken as it is, and
    /// the columns a view that names none stands for — every column of the base table, by logical name, and the system
    /// columns <c>_id</c>, <c>_created_at</c> and <c>_updated_at</c>, or every column of the base view.
    /// </summary>
    public async Task<ViewDefinition> WithColumnsAsync(ViewDefinition definition, CancellationToken cancellationToken = default)
    {
        var baseTable = await GetSourceAsync(definition.BaseTable, "baseTable", cancellationToken);
        var tables = await ReadTablesAsync(definition, baseTable, cancellationToken);

        // A view that names columns is what it says. One that names none (and does not group) selects the base table's
        // own columns, by the names its reads use — never its physical ones, which no request can then address.
        return definition with
        {
            Views = [.. _sources.Where(s => s.Value.IsView).Select(s => s.Key).Order(StringComparer.Ordinal)],
            Columns = definition.Columns.Count == 0 && definition.GroupBy.Count == 0
                ? baseTable.DefaultColumns
                : [.. definition.Columns.Select(c => WithType(c, baseTable, tables))],
        };
    }

    /// <summary>
    /// The column with a type, when it names none and is taken as it is from a table: the type of the column it is taken
    /// from, not "text". Expressions and aggregates keep what they declared.
    /// </summary>
    private static ViewColumnSpec WithType(ViewColumnSpec column, ViewSource baseTable, ViewTables tables) =>
        column is { DataType: null, Aggregation: null, Source: { Length: > 0 } source } && string.IsNullOrEmpty(column.Expression)
        && SourceType(source, baseTable, tables) is { } type
            ? new ViewColumnSpec { Source = column.Source, Alias = column.Alias, DataType = type }
            : column;

    private static MorphDataType? SourceType(string source, ViewSource baseTable, ViewTables tables)
    {
        var parts = source.Split('.', 2);
        var table = parts.Length == 1 ? baseTable : tables.ByName.TryGetValue(parts[0], out var named) ? named.Table : null;
        return table?.TypeOf(parts[^1]);
    }

    /// <summary>
    /// Builds a SQL SELECT statement from a view definition.
    /// </summary>
    public async Task<string> BuildSelectStatementAsync(
        ViewDefinition definition,
        CancellationToken cancellationToken = default)
    {
        // A join condition and a computed column's expression are caller-authored text that reaches
        // SQL verbatim -- the translator below swaps identifiers and passes everything else through
        // -- so they go through the same gate as an index predicate or a policy expression. Checked
        // before any metadata is read: a refused definition costs no round trip, and the failure
        // quotes the caller their own text rather than a Postgres syntax error.
        ValidateInlineExpressions(definition);

        var sb = new StringBuilder();

        // Load base table metadata
        var baseTable = await GetSourceAsync(definition.BaseTable, "baseTable", cancellationToken);
        var tables = await ReadTablesAsync(definition, baseTable, cancellationToken);

        // Build SELECT clause
        sb.Append("SELECT ");
        if (definition.Distinct)
        {
            sb.Append("DISTINCT ");
        }

        if (definition.Columns.Count == 0)
        {
            sb.Append('*');
        }
        else
        {
            var columnExpressions = new List<string>();
            foreach (var col in definition.Columns)
            {
                columnExpressions.Add(BuildColumnExpression(col, baseTable, tables));
            }
            sb.Append(string.Join(", ", columnExpressions));
        }

        // Build FROM clause
        sb.Append("\nFROM ");
        sb.Append(DdlBuilder.QuoteIdentifier(baseTable.PhysicalName));
        sb.Append(" AS ").Append(ViewNames.BaseQualifier);

        // Build JOIN clauses
        foreach (var join in definition.Joins)
        {
            var (qualifier, joinTable) = tables.ByName[ViewNames.Of(join)];

            sb.Append('\n');
            sb.Append(MapJoinType(join.JoinType));
            sb.Append(' ');
            sb.Append(DdlBuilder.QuoteIdentifier(joinTable.PhysicalName));
            if (!string.IsNullOrEmpty(join.Alias))
            {
                sb.Append(" AS ");
                sb.Append(DdlBuilder.QuoteIdentifier(join.Alias));
            }
            sb.Append(" ON ");
            sb.Append(TranslateIdentifiers(join.Condition, baseTable, tables));
            if (joinTable.SoftDeleteEnabled)
            {
                // In the ON clause, not the WHERE: a marked row is not joined, and an outer join keeps
                // the base row with nulls on that side, as it would for a row that is not there.
                sb.Append(" AND ");
                sb.Append(qualifier);
                sb.Append('.');
                sb.Append(SystemColumns.DeletedAt);
                sb.Append(" IS NULL");
            }
        }

        // Build WHERE clause. The declared filters are one parenthesised group, joined in order by each
        // filter's own operator, and the conditions MorphDB adds stand beside that group with AND -- so
        // an OR among the declared filters cannot reach past them.
        var whereParts = new List<string>();
        if (definition.Filters.Count > 0)
        {
            var declared = new StringBuilder();
            for (int i = 0; i < definition.Filters.Count; i++)
            {
                var filter = definition.Filters[i];
                if (i > 0)
                {
                    declared.Append(filter.LogicalOp == LogicalOperator.And ? " AND " : " OR ");
                }
                declared.Append(BuildFilterCondition(filter, baseTable, tables));
            }
            whereParts.Add($"({declared})");
        }

        // Add project isolation -- and, on a soft-delete base table, only the rows a list of it shows. A base view
        // holds both already.
        if (!baseTable.IsView)
        {
            whereParts.Add($"base_table.\"project_id\" = '{_projectId}'");
        }
        if (baseTable.SoftDeleteEnabled)
        {
            whereParts.Add($"base_table.{SystemColumns.DeletedAt} IS NULL");
        }

        if (whereParts.Count > 0)
        {
            sb.Append("\nWHERE ");
            sb.Append(string.Join(" AND ", whereParts));
        }

        // Build GROUP BY clause
        if (definition.GroupBy.Count > 0)
        {
            sb.Append("\nGROUP BY ");
            var groupByColumns = new List<string>();
            foreach (var col in definition.GroupBy)
            {
                var physicalName = TranslateColumnName(col, baseTable, tables);
                groupByColumns.Add(physicalName);
            }
            sb.Append(string.Join(", ", groupByColumns));
        }

        // Build ORDER BY clause
        if (definition.OrderBy.Count > 0)
        {
            sb.Append("\nORDER BY ");
            var orderClauses = new List<string>();
            foreach (var order in definition.OrderBy)
            {
                var physicalName = TranslateColumnName(order.Column, baseTable, tables);
                var direction = order.Descending ? " DESC" : " ASC";
                var nulls = order.NullOrdering == NullOrdering.First ? " NULLS FIRST" : " NULLS LAST";
                orderClauses.Add($"{physicalName}{direction}{nulls}");
            }
            sb.Append(string.Join(", ", orderClauses));
        }

        // Build LIMIT clause
        if (definition.Limit.HasValue)
        {
            sb.Append(CultureInfo.InvariantCulture, $"\nLIMIT {definition.Limit.Value}");
        }

        return sb.ToString();
    }

    private static string BuildColumnExpression(
        ViewColumnSpec col,
        ViewSource baseTable,
        ViewTables tables)
    {
        var sb = new StringBuilder();

        if (col.Aggregation.HasValue)
        {
            sb.Append(MapAggregationFunction(col.Aggregation.Value));
            sb.Append('(');
        }

        if (!string.IsNullOrEmpty(col.Source))
        {
            var physicalName = TranslateColumnName(col.Source, baseTable, tables);
            sb.Append(physicalName);
        }
        else if (!string.IsNullOrEmpty(col.Expression))
        {
            sb.Append(TranslateIdentifiers(col.Expression, baseTable, tables));
        }
        else
        {
            throw new InvalidOperationException($"Column '{col.Alias}' must have either Source or Expression.");
        }

        if (col.Aggregation.HasValue)
        {
            sb.Append(')');
        }

        sb.Append(" AS ");
        sb.Append(DdlBuilder.QuoteIdentifier(col.Alias));

        return sb.ToString();
    }

    private static string BuildFilterCondition(
        ViewFilterSpec filter,
        ViewSource baseTable,
        ViewTables tables)
    {
        var fieldPhysical = TranslateColumnName(filter.Field, baseTable, tables);
        var valueExpr = FormatFilterValue(filter.Value, filter.Operator);

        // contains/startswith/endswith match the value literally and ignore case, as they do on the
        // data and aggregate endpoints; the pattern is built here so the value's own % and _ are escaped.
        var likeValue = filter.Operator switch
        {
            FilterOperator.Contains => FormatFilterValue(LikePattern.Contains(filter.Value), FilterOperator.Equals),
            FilterOperator.StartsWith => FormatFilterValue(LikePattern.StartsWith(filter.Value), FilterOperator.Equals),
            FilterOperator.EndsWith => FormatFilterValue(LikePattern.EndsWith(filter.Value), FilterOperator.Equals),
            _ => valueExpr,
        };

        return filter.Operator switch
        {
            FilterOperator.Equals => $"{fieldPhysical} = {valueExpr}",
            FilterOperator.NotEquals => $"{fieldPhysical} <> {valueExpr}",
            FilterOperator.GreaterThan => $"{fieldPhysical} > {valueExpr}",
            FilterOperator.GreaterThanOrEquals => $"{fieldPhysical} >= {valueExpr}",
            FilterOperator.LessThan => $"{fieldPhysical} < {valueExpr}",
            FilterOperator.LessThanOrEquals => $"{fieldPhysical} <= {valueExpr}",
            FilterOperator.Like => $"{fieldPhysical} LIKE {valueExpr}",
            FilterOperator.ILike => $"{fieldPhysical} ILIKE {valueExpr}",
            FilterOperator.In => $"{fieldPhysical} IN ({valueExpr})",
            FilterOperator.NotIn => $"{fieldPhysical} NOT IN ({valueExpr})",
            FilterOperator.IsNull => $"{fieldPhysical} IS NULL",
            FilterOperator.IsNotNull => $"{fieldPhysical} IS NOT NULL",
            FilterOperator.Between => $"{fieldPhysical} BETWEEN {valueExpr}",
            FilterOperator.Contains or FilterOperator.StartsWith or FilterOperator.EndsWith => $"{fieldPhysical} ILIKE {likeValue}",
            _ => throw new NotSupportedException($"Filter operator '{filter.Operator}' is not supported.")
        };
    }

    private static string FormatFilterValue(object? value, FilterOperator op)
    {
        // Filter values cross the API boundary (and JSONB storage) as JsonElement; unwrap so the
        // type checks below quote/render them correctly instead of falling through to ToString().
        if (value is JsonElement { ValueKind: JsonValueKind.Number } number)
        {
            // As written: a JSON number is a PostgreSQL numeric constant, and a CLR reading would round a long one.
            return number.GetRawText();
        }

        value = JsonValueConverter.ToClrValue(value);

        if (value == null)
            return "NULL";

        if (op == FilterOperator.IsNull || op == FilterOperator.IsNotNull)
            return string.Empty;

        if (value is string strValue)
            return $"'{strValue.Replace("'", "''")}'";

        if (value is bool boolValue)
            return boolValue ? "true" : "false";

        if (value is IEnumerable<object> enumerable && op is FilterOperator.In or FilterOperator.NotIn)
        {
            var values = enumerable.Select(v => FormatFilterValue(v, FilterOperator.Equals));
            return string.Join(", ", values);
        }

        // A number is written in the invariant culture: a stored 1.5 is "1.5" in the view's SQL wherever
        // the service runs, not "1,5". Anything else that is not a number is a quoted literal PostgreSQL
        // reads as the column's type.
        return value switch
        {
            sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal =>
                ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture),
            IFormattable formattable => $"'{formattable.ToString(value is DateTimeOffset or DateTime or DateOnly ? "O" : null, CultureInfo.InvariantCulture).Replace("'", "''")}'",
            _ => $"'{(value.ToString() ?? string.Empty).Replace("'", "''")}'",
        };
    }

    private static string TranslateColumnName(
        string logicalName,
        ViewSource baseTable,
        ViewTables tables)
    {
        // Check for table prefix (e.g., "orders.customer_id")
        var parts = logicalName.Split('.', 2);
        if (parts.Length == 2)
        {
            tables.Names.ValidateReference(logicalName);
            if (!tables.ByName.TryGetValue(parts[0], out var named))
            {
                // No table of this view: PostgreSQL refuses it, and the refusal says what a name may be.
                return $"{DdlBuilder.QuoteIdentifier(parts[0])}.{DdlBuilder.QuoteIdentifier(parts[1])}";
            }

            return $"{named.Qualifier}.{DdlBuilder.QuoteIdentifier(named.Table.PhysicalColumn(parts[1]) ?? parts[1])}";
        }

        // Look in base table
        if (baseTable.PhysicalColumn(logicalName) is { } baseColumn)
        {
            return $"base_table.{DdlBuilder.QuoteIdentifier(baseColumn)}";
        }

        // System columns use logical = physical
        if (logicalName.StartsWith('_'))
        {
            return $"base_table.{DdlBuilder.QuoteIdentifier(logicalName)}";
        }

        return DdlBuilder.QuoteIdentifier(logicalName);
    }

    /// <summary>
    /// Refuses a definition whose join condition or column expression is not one a view may hold. A view a release before
    /// this gate stored may hold one, so a read asks too: what is refused when declared is refused when read.
    /// </summary>
    internal static void ValidateInlineExpressions(ViewDefinition definition)
    {
        if (definition.Limit is < 0)
        {
            // PostgreSQL creates a view over LIMIT -5 and only fails when the view is read.
            throw new ValidationException("limit", "must not be negative.");
        }

        foreach (var join in definition.Joins)
        {
            InlineExpressionValidator.Validate(join.Condition, "Join condition");
        }

        foreach (var column in definition.Columns)
        {
            if (!string.IsNullOrEmpty(column.Expression))
            {
                InlineExpressionValidator.Validate(column.Expression, "View column");
            }
        }
    }

    /// <summary>
    /// Translates logical column references embedded in a free-form condition or expression
    /// string (e.g. "orders.customer_id = customers._id", "price * quantity") to their physical
    /// equivalents through <see cref="SqlIdentifierRewriter"/> — the rule row-level security
    /// predicates follow too. Unlike <see cref="TranslateColumnName"/> -- which is only ever
    /// called with text already known to be a column reference (Source/GroupBy/OrderBy) and so can
    /// safely quote-and-assume on a miss -- a token here that fails to resolve is left as-is, since
    /// it may well be a keyword or function name rather than an unknown column.
    /// </summary>
    private static string TranslateIdentifiers(string text, ViewSource baseTable, ViewTables tables) =>
        SqlIdentifierRewriter.Rewrite(text, token => TranslateColumnReference(token, baseTable, tables));

    private static string? TranslateColumnReference(string token, ViewSource baseTable, ViewTables tables)
    {
        var parts = token.Split('.', 2);
        if (parts.Length == 2)
        {
            tables.Names.ValidateReference(token);
            if (!tables.ByName.TryGetValue(parts[0], out var named))
            {
                return null;
            }

            var column = named.Table.PhysicalColumn(parts[1])
                ?? (parts[1].StartsWith('_') ? parts[1] : null);
            return column is null ? null : $"{named.Qualifier}.{DdlBuilder.QuoteIdentifier(column)}";
        }

        if (baseTable.PhysicalColumn(token) is { } baseColumn)
        {
            return $"{ViewNames.BaseQualifier}.{DdlBuilder.QuoteIdentifier(baseColumn)}";
        }

        // System columns use logical = physical, same rule TranslateColumnName applies.
        return token.StartsWith('_') ? $"{ViewNames.BaseQualifier}.{DdlBuilder.QuoteIdentifier(token)}" : null;
    }

    /// <summary>The tables a view reads: what each name stands for, and what the statement calls it.</summary>
    private sealed record ViewTables(ViewNames Names, IReadOnlyDictionary<string, (string Qualifier, ViewSource Table)> ByName);

    /// <summary>
    /// The base table is <c>base_table</c> in the statement, an aliased join its alias, and any other join the table's
    /// physical name -- what the FROM and JOIN clauses introduce, so a name a caller writes resolves to a table the
    /// statement can see.
    /// </summary>
    private async Task<ViewTables> ReadTablesAsync(ViewDefinition definition, ViewSource baseTable, CancellationToken cancellationToken)
    {
        var names = ViewNames.Of(definition);
        names.Validate();

        var tables = new Dictionary<string, (string Qualifier, ViewSource Table)>(StringComparer.Ordinal)
        {
            [definition.BaseTable] = (ViewNames.BaseQualifier, baseTable),
        };
        foreach (var join in definition.Joins)
        {
            var table = await GetSourceAsync(join.Table, "joins", cancellationToken);
            var qualifier = DdlBuilder.QuoteIdentifier(string.IsNullOrEmpty(join.Alias) ? table.PhysicalName : join.Alias);
            tables[ViewNames.Of(join)] = (qualifier, table);
            if (names.Tables.ContainsKey(join.Table))
            {
                tables.TryAdd(join.Table, (qualifier, table));
            }
        }

        return new ViewTables(names, tables);
    }

    /// <summary>The table called <paramref name="name"/>, or the view.</summary>
    /// <exception cref="TableNotFoundException">There is neither.</exception>
    /// <exception cref="ValidationException">It is a materialized view, which no view reads.</exception>
    private async Task<ViewSource> GetSourceAsync(string name, string field, CancellationToken cancellationToken)
    {
        if (_sources.TryGetValue(name, out var known))
        {
            return known;
        }

        var table = _views.Contains(name)
            ? null
            : await _metadataRepository.GetTableByNameAsync(_projectId, name, includeColumns: true, cancellationToken);
        return _sources[name] = table is not null
            ? ViewSource.Of(table)
            : ViewSource.Of(await GetReadableViewAsync(name, field, cancellationToken));
    }

    private async Task<ViewMetadata> GetReadableViewAsync(string name, string field, CancellationToken cancellationToken)
    {
        var view = await _viewRepository.GetViewByNameAsync(_projectId, name, cancellationToken)
            ?? throw new TableNotFoundException(name);
        if (view.IsMaterialized)
        {
            // No policy filters the copy, and only a read of the copy itself asks whether the caller may have it.
            throw new ValidationException(
                field, $"cannot read '{name}': it is a materialized view, a stored copy no row-level security policy filters. "
                + "Read a plain view, or the tables it is made from.");
        }

        ValidateInlineExpressions(view.Definition);
        return view;
    }

    private static string MapJoinType(ViewJoinType joinType) => joinType switch
    {
        ViewJoinType.Inner => "INNER JOIN",
        ViewJoinType.Left => "LEFT JOIN",
        ViewJoinType.Right => "RIGHT JOIN",
        ViewJoinType.Full => "FULL OUTER JOIN",
        ViewJoinType.Cross => "CROSS JOIN",
        _ => "LEFT JOIN"
    };

    private static string MapAggregationFunction(AggregationFunction func) => func switch
    {
        AggregationFunction.Count => "COUNT",
        AggregationFunction.Sum => "SUM",
        AggregationFunction.Avg => "AVG",
        AggregationFunction.Min => "MIN",
        AggregationFunction.Max => "MAX",
        AggregationFunction.ArrayAgg => "ARRAY_AGG",
        AggregationFunction.StringAgg => "STRING_AGG",
        AggregationFunction.First => "FIRST_VALUE",
        AggregationFunction.Last => "LAST_VALUE",
        _ => "COUNT"
    };
}
