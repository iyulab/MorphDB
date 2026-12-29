using System.Globalization;
using System.Text.RegularExpressions;
using MorphDB.Core.Models;
using MorphDB.Core.Pipeline;
using MorphDB.Npgsql.Infrastructure;

namespace MorphDB.Npgsql.Pipeline.Validators;

/// <summary>
/// Validates CHECK constraints at application layer.
/// Supports simple expressions like "price > 0" or "end_date > start_date".
/// Also supports compound expressions with AND/OR operators.
/// Examples: "price > 0 AND quantity >= 1", "status = 'active' OR status = 'pending'"
/// </summary>
public sealed partial class CheckValidator : IValidator
{
    public int Order => PipelineOrder.CheckValidator;

    public bool ReadsStoredRows(IWriteContext context) => false;

    public bool ShouldExecute(IWriteContext context)
    {
        return context.Options.ValidateCheck
            && context.OperationType is WriteOperationType.Insert or WriteOperationType.Update or WriteOperationType.Upsert;
    }

    public Task ExecuteAsync(IWriteContext context)
    {
        // An insert is the whole row. A change is judged here only by the CHECKs it names every column of; one that
        // compares a named column with a stored one is judged on the row the write leaves (SplitChecks), and one none
        // of whose columns the change names is unchanged by it and is not asked again.
        var checks = context.OperationType is WriteOperationType.Update or WriteOperationType.Upsert
            ? ChecksTouchedBy(context.Table, context.Data).Where(c => !IsSplit(context.Table, c, context.Data)).ToList()
            : CheckedColumns(context.Table).ToList();

        foreach (var violation in Violations(context.Table, checks, context.Data, stored: null))
        {
            ((WriteContext)context).AddError(violation.Field, ValidationErrorCodes.CheckViolation, violation.Message, violation.Value);
        }

        return Task.CompletedTask;
    }

    /// <summary>A CHECK a change would leave broken: the column that carries it, what it says, and the value it stands on.</summary>
    internal sealed record CheckViolation(string Field, string Message, object? Value);

    /// <summary>
    /// The CHECKs that <paramref name="change"/> leaves broken, judged on the row it makes: the stored values
    /// (<paramref name="stored"/>, when there is one) under the ones the change names.
    /// </summary>
    internal static IEnumerable<CheckViolation> Violations(
        TableMetadata table,
        IEnumerable<ColumnMetadata> checks,
        IDictionary<string, object?> change,
        IDictionary<string, object?>? stored)
    {
        IDictionary<string, object?> row = change;
        if (stored is not null)
        {
            row = new Dictionary<string, object?>(stored);
            foreach (var (field, named) in change)
                row[field] = named;
        }

        // Every field a CHECK reads, as its column stores it: what the request wrote and what the row holds are then
        // the same kind of value, and a comparison between them says what the database would.
        CheckOperand? Read(string field)
        {
            var column = ColumnOf(table, field);
            return row.TryGetValue(column?.LogicalName ?? field, out var raw) ? CheckOperand.Of(raw, column?.DataType) : null;
        }

        foreach (var column in checks)
        {
            if (!row.TryGetValue(column.LogicalName, out var raw))
                continue;

            if (!EvaluateCheckExpression(column.CheckExpression!, Read(column.LogicalName), Read))
            {
                // The value as it was given, a number with every digit it was written with.
                var value = Read(column.LogicalName)?.Value is decimal number ? number : JsonValueConverter.ToClrValue(raw);
                var shown = Convert.ToString(value, CultureInfo.InvariantCulture);
                yield return new CheckViolation(
                    column.LogicalName,
                    change.ContainsKey(column.LogicalName)
                        ? $"Value '{shown}' violates check constraint: {column.CheckExpression}"
                        : $"The row would violate check constraint '{column.CheckExpression}': '{column.LogicalName}' is {shown} and this change leaves it so.",
                    value);
            }
        }
    }

    private static IEnumerable<ColumnMetadata> CheckedColumns(TableMetadata table) =>
        table.Columns.Where(c => !string.IsNullOrEmpty(c.CheckExpression) && c.IsActive);

    /// <summary>
    /// The column a CHECK's field names: the one of exactly that name, or else the one that differs only in case — as the
    /// declaration accepted it. A row is keyed by the names its columns were declared with, so a field is looked up in it
    /// by its column's name, not by the way the CHECK writes it. Null for a field that is no column of the table.
    /// </summary>
    private static ColumnMetadata? ColumnOf(TableMetadata table, string field) =>
        table.Columns.FirstOrDefault(c => c.LogicalName == field)
        ?? table.Columns.FirstOrDefault(c => c.LogicalName.Equals(field, StringComparison.OrdinalIgnoreCase));

    /// <summary>The columns a CHECK reads, by the names they were declared with: its own and every one its expression names.</summary>
    private static IEnumerable<string> ReferencedFields(TableMetadata table, ColumnMetadata column) =>
        CheckGrammar.Fields(column.CheckExpression!).Select(f => ColumnOf(table, f)?.LogicalName ?? f).Append(column.LogicalName);

    /// <summary>The CHECKs of <paramref name="table"/> that read at least one column <paramref name="change"/> names.</summary>
    internal static List<ColumnMetadata> ChecksTouchedBy(TableMetadata table, IDictionary<string, object?> change) =>
        [.. CheckedColumns(table).Where(c => ReferencedFields(table, c).Any(change.ContainsKey))];

    /// <summary>
    /// The CHECKs that compare a column <paramref name="change"/> names with one it does not. The request cannot say
    /// whether they hold, and a stored row read ahead of the write cannot either: another write may change the other
    /// column in between, and each of the two then passes on the row the other is about to replace. They are judged on
    /// the row as the statement returns it — the write holds the row's lock by then — before the write is committed.
    /// </summary>
    internal static List<ColumnMetadata> SplitChecks(TableMetadata table, IDictionary<string, object?> change) =>
        [.. ChecksTouchedBy(table, change).Where(c => IsSplit(table, c, change))];

    private static bool IsSplit(TableMetadata table, ColumnMetadata check, IDictionary<string, object?> change) =>
        !ReferencedFields(table, check).All(change.ContainsKey);

    /// <summary>The columns of <paramref name="table"/> that <paramref name="checks"/> read.</summary>
    internal static IReadOnlyList<ColumnMetadata> ColumnsRead(TableMetadata table, IEnumerable<ColumnMetadata> checks)
    {
        var logical = checks.SelectMany(c => ReferencedFields(table, c)).ToHashSet();
        return [.. table.Columns.Where(c => logical.Contains(c.LogicalName))];
    }

    /// <summary>
    /// Evaluates a check expression that may contain AND/OR compound expressions.
    /// Supports: field &gt; value, field &gt;= value, field &lt; value, field &lt;= value,
    ///           field1 &gt; field2, field1 &lt; field2, etc.
    /// Also supports: expr1 AND expr2, expr1 OR expr2, and nested expressions.
    /// </summary>
    /// <param name="expression">The CHECK, or one part of it.</param>
    /// <param name="own">The value of the column that carries the CHECK; a CHECK on no value passes, as in SQL.</param>
    /// <param name="read">The value of a field the expression names, or null when the row has none.</param>
    private static bool EvaluateCheckExpression(string expression, CheckOperand? own, Func<string, CheckOperand?> read)
    {
        if (own is null)
            return true; // NULL values bypass check constraints

        expression = expression.Trim();

        // Remove outer parentheses if present
        while (expression.StartsWith('(') && expression.EndsWith(')') && Infrastructure.CheckGrammar.IsBalanced(expression[1..^1]))
        {
            expression = expression[1..^1].Trim();
        }

        // Check for OR operator (lowest precedence, evaluated first to split)
        var orSplit = Infrastructure.CheckGrammar.SplitByLogicalOperator(expression, "OR");
        if (orSplit.Count > 1)
        {
            // OR: true if any sub-expression is true
            return orSplit.Any(subExpr => EvaluateCheckExpression(subExpr, own, read));
        }

        // Check for AND operator
        var andSplit = Infrastructure.CheckGrammar.SplitByLogicalOperator(expression, "AND");
        if (andSplit.Count > 1)
        {
            // AND: true only if all sub-expressions are true
            return andSplit.All(subExpr => EvaluateCheckExpression(subExpr, own, read));
        }

        // Evaluate as simple expression
        return EvaluateSimpleExpression(expression, read);
    }

    /// <summary>
    /// Evaluates a simple (non-compound) check expression.
    /// </summary>
    private static bool EvaluateSimpleExpression(string expression, Func<string, CheckOperand?> read)
    {
        expression = expression.Trim();

        // Remove parentheses if present
        while (expression.StartsWith('(') && expression.EndsWith(')'))
        {
            expression = expression[1..^1].Trim();
        }

        // Pattern: field operator value
        // Examples: "price > 0", "quantity >= 1", "age < 150"
        var simpleMatch = Infrastructure.CheckGrammar.SimplePattern().Match(expression);
        if (simpleMatch.Success)
        {
            var field = read(simpleMatch.Groups["field"].Value.Trim());
            if (field is not null)
            {
                var literal = CheckOperand.Literal(simpleMatch.Groups["value"].Value.Trim(), field.Type);
                return literal is null || CheckOperand.Satisfies(field, simpleMatch.Groups["op"].Value.Trim(), literal);
            }
        }

        // Pattern: field1 operator field2
        // Examples: "end_date > start_date"
        var crossFieldMatch = Infrastructure.CheckGrammar.CrossFieldPattern().Match(expression);
        if (crossFieldMatch.Success)
        {
            var left = read(crossFieldMatch.Groups["field1"].Value.Trim());
            var right = read(crossFieldMatch.Groups["field2"].Value.Trim());

            if (left is not null && right is not null)
            {
                return CheckOperand.Satisfies(left, crossFieldMatch.Groups["op"].Value.Trim(), right);
            }
        }

        // Pattern: field MATCHES 'regex_pattern'
        // Supports regex validation for CHECK expressions generated from @pattern annotations.
        var matchesMatch = Infrastructure.CheckGrammar.MatchesPattern().Match(expression);
        if (matchesMatch.Success)
        {
            if (read(matchesMatch.Groups["field"].Value.Trim())?.Written is { } text)
            {
                try
                {
                    return Regex.IsMatch(text, matchesMatch.Groups["pattern"].Value);
                }
                catch (ArgumentException)
                {
                    return true; // Invalid regex patterns pass validation
                }
            }
            return true; // Non-string or null values pass
        }

        // Unknown expression format, assume valid
        return true;
    }
}
