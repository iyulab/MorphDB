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
    private readonly Dictionary<string, TableMetadata> _tableCache = new();

    public ViewQueryBuilder(IMetadataRepository metadataRepository, Guid projectId)
    {
        _metadataRepository = metadataRepository;
        _projectId = projectId;
    }

    /// <summary>
    /// The definition with the columns a view that names none stands for: every column of the base table, by logical
    /// name, with its type, and the system columns <c>_id</c>, <c>_created_at</c> and <c>_updated_at</c>. A definition that
    /// names columns, or groups, is returned as it is.
    /// </summary>
    public async Task<ViewDefinition> WithColumnsAsync(ViewDefinition definition, CancellationToken cancellationToken = default)
    {
        // A view that names columns is what it says. One that names none (and does not group) selects the base table's
        // own columns, by the names its reads use — never its physical ones, which no request can then address.
        if (definition.Columns.Count > 0 || definition.GroupBy.Count > 0)
        {
            return await WithColumnTypesAsync(definition, cancellationToken);
        }

        var baseTable = await GetTableMetadataAsync(definition.BaseTable, cancellationToken)
            ?? throw new MorphDB.Core.Exceptions.TableNotFoundException(definition.BaseTable);

        List<ViewColumnSpec> columns =
        [
            new() { Source = SystemColumns.Id, Alias = SystemColumns.Id, DataType = MorphDataType.Uuid },
            new() { Source = SystemColumns.CreatedAt, Alias = SystemColumns.CreatedAt, DataType = MorphDataType.DateTime },
            new() { Source = SystemColumns.UpdatedAt, Alias = SystemColumns.UpdatedAt, DataType = MorphDataType.DateTime },
            .. baseTable.Columns
                .Where(c => c is { IsSystemColumn: false, IsActive: true, IsDerived: false })
                .OrderBy(c => c.OrdinalPosition)
                .Select(c => new ViewColumnSpec { Source = c.LogicalName, Alias = c.LogicalName, DataType = c.DataType }),
        ];

        return new ViewDefinition
        {
            BaseTable = definition.BaseTable,
            Joins = definition.Joins,
            Columns = columns,
            Filters = definition.Filters,
            GroupBy = definition.GroupBy,
            OrderBy = definition.OrderBy,
            Limit = definition.Limit,
            Distinct = definition.Distinct,
        };
    }

    /// <summary>
    /// The definition with the type of each plain column that names none: a column taken as it is from a table has the
    /// type of the column it is taken from, not "text". Expressions and aggregates keep what they declared.
    /// </summary>
    private async Task<ViewDefinition> WithColumnTypesAsync(ViewDefinition definition, CancellationToken cancellationToken)
    {
        var columns = new List<ViewColumnSpec>(definition.Columns.Count);
        foreach (var column in definition.Columns)
        {
            var type = column is { DataType: null, Aggregation: null, Source: { Length: > 0 } source } && string.IsNullOrEmpty(column.Expression)
                ? await SourceTypeAsync(definition.BaseTable, source, cancellationToken)
                : null;
            columns.Add(type is null
                ? column
                : new ViewColumnSpec { Source = column.Source, Expression = column.Expression, Alias = column.Alias, DataType = type, Aggregation = column.Aggregation });
        }

        return new ViewDefinition
        {
            BaseTable = definition.BaseTable,
            Joins = definition.Joins,
            Columns = columns,
            Filters = definition.Filters,
            GroupBy = definition.GroupBy,
            OrderBy = definition.OrderBy,
            Limit = definition.Limit,
            Distinct = definition.Distinct,
        };
    }

    private async Task<MorphDataType?> SourceTypeAsync(string baseTable, string source, CancellationToken cancellationToken)
    {
        var parts = source.Split('.', 2);
        var tableName = parts.Length == 2 ? parts[0] : baseTable;
        var columnName = parts.Length == 2 ? parts[1] : source;
        var table = await GetTableMetadataAsync(tableName, cancellationToken);
        if (table?.Columns.FirstOrDefault(c => c.LogicalName == columnName) is { } column)
        {
            return column.DataType;
        }

        return columnName switch
        {
            SystemColumns.Id => MorphDataType.Uuid,
            SystemColumns.CreatedAt or SystemColumns.UpdatedAt => MorphDataType.DateTime,
            _ => null,
        };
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
        var baseTable = await GetTableMetadataAsync(definition.BaseTable, cancellationToken);
        if (baseTable == null)
        {
            throw new MorphDB.Core.Exceptions.TableNotFoundException(definition.BaseTable);
        }

        // Maps each join's *logical* table name to the SQL qualifier it is actually reachable
        // under in this statement's FROM/JOIN clauses -- "base_table" for the base table, the
        // declared alias for an aliased join, or the join table's physical name when unaliased
        // (matching exactly what the FROM/JOIN loop below emits). Built up front so a condition's
        // "orders.customer_id" resolves to the same table the query can actually see, rather than
        // a logical name no FROM/JOIN clause ever introduces.
        var tableQualifiers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [definition.BaseTable] = "base_table"
        };
        foreach (var join in definition.Joins)
        {
            var joinTable = await GetTableMetadataAsync(join.Table, cancellationToken);
            if (joinTable != null)
            {
                tableQualifiers[join.Table] = !string.IsNullOrEmpty(join.Alias)
                    ? DdlBuilder.QuoteIdentifier(join.Alias)
                    : DdlBuilder.QuoteIdentifier(joinTable.PhysicalName);
            }
        }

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
                columnExpressions.Add(await BuildColumnExpressionAsync(col, baseTable, tableQualifiers, cancellationToken));
            }
            sb.Append(string.Join(", ", columnExpressions));
        }

        // Build FROM clause
        sb.Append("\nFROM ");
        sb.Append(DdlBuilder.QuoteIdentifier(baseTable.PhysicalName));
        sb.Append(" AS base_table");

        // Build JOIN clauses
        foreach (var join in definition.Joins)
        {
            var joinTable = await GetTableMetadataAsync(join.Table, cancellationToken);
            if (joinTable == null)
            {
                throw new MorphDB.Core.Exceptions.TableNotFoundException(join.Table);
            }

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
            sb.Append(await TranslateConditionAsync(join.Condition, baseTable, tableQualifiers, cancellationToken));
            if (joinTable.SoftDeleteEnabled)
            {
                // In the ON clause, not the WHERE: a marked row is not joined, and an outer join keeps
                // the base row with nulls on that side, as it would for a row that is not there.
                sb.Append(" AND ");
                sb.Append(tableQualifiers[join.Table]);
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
                declared.Append(await BuildFilterConditionAsync(filter, baseTable, tableQualifiers, cancellationToken));
            }
            whereParts.Add($"({declared})");
        }

        // Add project isolation -- and, on a soft-delete base table, only the rows a list of it shows.
        whereParts.Add($"base_table.\"project_id\" = '{_projectId}'");
        if (baseTable.SoftDeleteEnabled)
        {
            whereParts.Add($"base_table.{SystemColumns.DeletedAt} IS NULL");
        }

        sb.Append("\nWHERE ");
        sb.Append(string.Join(" AND ", whereParts));

        // Build GROUP BY clause
        if (definition.GroupBy.Count > 0)
        {
            sb.Append("\nGROUP BY ");
            var groupByColumns = new List<string>();
            foreach (var col in definition.GroupBy)
            {
                var physicalName = await TranslateColumnNameAsync(col, baseTable, tableQualifiers, cancellationToken);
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
                var physicalName = await TranslateColumnNameAsync(order.Column, baseTable, tableQualifiers, cancellationToken);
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

    private async Task<string> BuildColumnExpressionAsync(
        ViewColumnSpec col,
        TableMetadata baseTable,
        IReadOnlyDictionary<string, string> tableQualifiers,
        CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();

        if (col.Aggregation.HasValue)
        {
            sb.Append(MapAggregationFunction(col.Aggregation.Value));
            sb.Append('(');
        }

        if (!string.IsNullOrEmpty(col.Source))
        {
            var physicalName = await TranslateColumnNameAsync(col.Source, baseTable, tableQualifiers, cancellationToken);
            sb.Append(physicalName);
        }
        else if (!string.IsNullOrEmpty(col.Expression))
        {
            sb.Append(await TranslateExpressionAsync(col.Expression, baseTable, tableQualifiers, cancellationToken));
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

    private async Task<string> BuildFilterConditionAsync(
        ViewFilterSpec filter,
        TableMetadata baseTable,
        IReadOnlyDictionary<string, string> tableQualifiers,
        CancellationToken cancellationToken)
    {
        var fieldPhysical = await TranslateColumnNameAsync(filter.Field, baseTable, tableQualifiers, cancellationToken);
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

    private async Task<string> TranslateColumnNameAsync(
        string logicalName,
        TableMetadata baseTable,
        IReadOnlyDictionary<string, string> tableQualifiers,
        CancellationToken cancellationToken)
    {
        // Check for table prefix (e.g., "orders.customer_id")
        var parts = logicalName.Split('.', 2);
        if (parts.Length == 2)
        {
            var tableName = parts[0];
            var columnName = parts[1];
            var qualifier = tableQualifiers.TryGetValue(tableName, out var mapped)
                ? mapped
                : DdlBuilder.QuoteIdentifier(tableName);
            var table = await GetTableMetadataAsync(tableName, cancellationToken);
            if (table != null)
            {
                var column = table.Columns.FirstOrDefault(c => c.LogicalName == columnName);
                if (column != null)
                {
                    return $"{qualifier}.{DdlBuilder.QuoteIdentifier(column.PhysicalName)}";
                }
            }
            return $"{qualifier}.{DdlBuilder.QuoteIdentifier(columnName)}";
        }

        // Look in base table
        var baseColumn = baseTable.Columns.FirstOrDefault(c => c.LogicalName == logicalName);
        if (baseColumn != null)
        {
            return $"base_table.{DdlBuilder.QuoteIdentifier(baseColumn.PhysicalName)}";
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

    private Task<string> TranslateConditionAsync(
        string condition,
        TableMetadata baseTable,
        IReadOnlyDictionary<string, string> tableQualifiers,
        CancellationToken cancellationToken) =>
        TranslateIdentifiersAsync(condition, baseTable, tableQualifiers, cancellationToken);

    private Task<string> TranslateExpressionAsync(
        string expression,
        TableMetadata baseTable,
        IReadOnlyDictionary<string, string> tableQualifiers,
        CancellationToken cancellationToken) =>
        TranslateIdentifiersAsync(expression, baseTable, tableQualifiers, cancellationToken);

    /// <summary>
    /// Translates logical column references embedded in a free-form condition or expression
    /// string (e.g. "orders.customer_id = customers._id", "price * quantity") to their physical
    /// equivalents through <see cref="SqlIdentifierRewriter"/> — the rule row-level security
    /// predicates follow too. Unlike <see cref="TranslateColumnNameAsync"/> -- which is only ever
    /// called with text already known to be a column reference (Source/GroupBy/OrderBy) and so can
    /// safely quote-and-assume on a miss -- a token here that fails to resolve is left as-is, since
    /// it may well be a keyword or function name rather than an unknown column.
    /// </summary>
    private async Task<string> TranslateIdentifiersAsync(
        string text,
        TableMetadata baseTable,
        IReadOnlyDictionary<string, string> tableQualifiers,
        CancellationToken cancellationToken)
    {
        // Resolve every table a dotted reference names first, so the rewrite itself is synchronous.
        var tables = new Dictionary<string, TableMetadata?>(StringComparer.Ordinal);
        foreach (var identifier in SqlIdentifierRewriter.Identifiers(text))
        {
            var dot = identifier.IndexOf('.', StringComparison.Ordinal);
            if (dot > 0 && !tables.ContainsKey(identifier[..dot]))
            {
                tables[identifier[..dot]] = await GetTableMetadataAsync(identifier[..dot], cancellationToken);
            }
        }

        return SqlIdentifierRewriter.Rewrite(text, token => TranslateColumnReference(token, baseTable, tables, tableQualifiers));
    }

    private static string? TranslateColumnReference(
        string token,
        TableMetadata baseTable,
        IReadOnlyDictionary<string, TableMetadata?> tables,
        IReadOnlyDictionary<string, string> tableQualifiers)
    {
        var parts = token.Split('.', 2);
        if (parts.Length == 2)
        {
            var column = tables.GetValueOrDefault(parts[0])?.Columns.FirstOrDefault(c => c.LogicalName == parts[1]);
            if (column == null)
            {
                return null;
            }

            var qualifier = tableQualifiers.TryGetValue(parts[0], out var mapped)
                ? mapped
                : DdlBuilder.QuoteIdentifier(parts[0]);
            return $"{qualifier}.{DdlBuilder.QuoteIdentifier(column.PhysicalName)}";
        }

        var baseColumn = baseTable.Columns.FirstOrDefault(c => c.LogicalName == token);
        if (baseColumn != null)
        {
            return $"base_table.{DdlBuilder.QuoteIdentifier(baseColumn.PhysicalName)}";
        }

        // System columns use logical = physical, same rule TranslateColumnNameAsync applies.
        return token.StartsWith('_') ? $"base_table.{DdlBuilder.QuoteIdentifier(token)}" : null;
    }

    private async Task<TableMetadata?> GetTableMetadataAsync(string tableName, CancellationToken cancellationToken)
    {
        if (_tableCache.TryGetValue(tableName, out var cached))
        {
            return cached;
        }

        var metadata = await _metadataRepository.GetTableByNameAsync(_projectId, tableName, includeColumns: true, cancellationToken);
        if (metadata != null)
        {
            _tableCache[tableName] = metadata;
        }

        return metadata;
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
