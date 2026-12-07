using AwesomeAssertions;
using MorphDB.Core.Models;
using MorphDB.Core.Pipeline;
using MorphDB.Npgsql.Pipeline;
using MorphDB.Npgsql.Pipeline.Validators;

namespace MorphDB.Tests.Unit;

/// <summary>
/// Tests for CheckValidator, particularly AND/OR compound expression support.
/// </summary>
public class CheckValidatorTests
{
    private readonly CheckValidator _validator;

    public CheckValidatorTests()
    {
        _validator = new CheckValidator();
    }

    [Theory]
    [InlineData("price > 0", 10, true)]
    [InlineData("price > 0", -5, false)]
    [InlineData("price >= 0", 0, true)]
    [InlineData("price < 100", 50, true)]
    [InlineData("price <= 100", 100, true)]
    public void SimpleExpression_ShouldEvaluateCorrectly(string expression, object value, bool expected)
    {
        // Arrange
        var context = CreateMockContext("price", expression, value);

        // Act
        _validator.ExecuteAsync(context);

        // Assert
        if (expected)
        {
            context.Errors.Should().BeEmpty();
        }
        else
        {
            context.Errors.Should().NotBeEmpty();
        }
    }

    [Theory]
    [InlineData("price > 0 AND quantity >= 1", 10, 5, true)]
    [InlineData("price > 0 AND quantity >= 1", 10, 0, false)]
    [InlineData("price > 0 AND quantity >= 1", -5, 5, false)]
    [InlineData("price > 0 AND quantity >= 1", -5, 0, false)]
    public void AndExpression_ShouldEvaluateCorrectly(string expression, object priceValue, object quantityValue, bool expected)
    {
        // Arrange
        var context = CreateMockContextWithMultipleFields("price", expression, priceValue,
            new Dictionary<string, object?> { ["price"] = priceValue, ["quantity"] = quantityValue });

        // Act
        _validator.ExecuteAsync(context);

        // Assert
        if (expected)
        {
            context.Errors.Should().BeEmpty();
        }
        else
        {
            context.Errors.Should().NotBeEmpty();
        }
    }

    [Theory]
    [InlineData("status = 'active' OR status = 'pending'", "active", true)]
    [InlineData("status = 'active' OR status = 'pending'", "pending", true)]
    [InlineData("status = 'active' OR status = 'pending'", "inactive", false)]
    public void OrExpression_ShouldEvaluateCorrectly(string expression, string value, bool expected)
    {
        // Arrange
        var context = CreateMockContext("status", expression, value);

        // Act
        _validator.ExecuteAsync(context);

        // Assert
        if (expected)
        {
            context.Errors.Should().BeEmpty();
        }
        else
        {
            context.Errors.Should().NotBeEmpty();
        }
    }

    [Theory]
    [InlineData("(price > 0 AND price < 100) OR quantity = 0", 50, 5, true)]  // price valid
    [InlineData("(price > 0 AND price < 100) OR quantity = 0", 150, 0, true)] // quantity = 0
    [InlineData("(price > 0 AND price < 100) OR quantity = 0", -10, 5, false)] // neither valid
    public void NestedExpression_ShouldEvaluateCorrectly(string expression, object priceValue, object quantityValue, bool expected)
    {
        // Arrange
        var context = CreateMockContextWithMultipleFields("price", expression, priceValue,
            new Dictionary<string, object?> { ["price"] = priceValue, ["quantity"] = quantityValue });

        // Act
        _validator.ExecuteAsync(context);

        // Assert
        if (expected)
        {
            context.Errors.Should().BeEmpty();
        }
        else
        {
            context.Errors.Should().NotBeEmpty();
        }
    }

    [Fact]
    public void NullValue_ShouldBypassCheckConstraint()
    {
        // Arrange
        var context = CreateMockContext("price", "price > 0", null);

        // Act
        _validator.ExecuteAsync(context);

        // Assert
        context.Errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData("end_date > start_date")]
    public void CrossFieldExpression_ShouldEvaluateCorrectly(string expression)
    {
        // Arrange
        var startDate = DateTimeOffset.UtcNow.AddDays(-1);
        var endDate = DateTimeOffset.UtcNow.AddDays(1);

        var context = CreateMockContextWithMultipleFields("end_date", expression, endDate,
            new Dictionary<string, object?> { ["end_date"] = endDate, ["start_date"] = startDate });

        // Act
        _validator.ExecuteAsync(context);

        // Assert
        context.Errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData("email MATCHES '^[^@]+@[^@]+\\.[^@]+$'", "user@example.com", true)]
    [InlineData("email MATCHES '^[^@]+@[^@]+\\.[^@]+$'", "invalid-email", false)]
    [InlineData("code MATCHES '^[A-Z]{3}-\\d{4}$'", "ABC-1234", true)]
    [InlineData("code MATCHES '^[A-Z]{3}-\\d{4}$'", "abc-1234", false)]
    [InlineData("code MATCHES '^[A-Z]{3}-\\d{4}$'", "ABCD-123", false)]
    public void MatchesExpression_ShouldEvaluateCorrectly(string expression, string value, bool expected)
    {
        // Arrange
        var columnName = expression.Split(' ')[0];
        var context = CreateMockContextForString(columnName, expression, value);

        // Act
        _validator.ExecuteAsync(context);

        // Assert
        if (expected)
        {
            context.Errors.Should().BeEmpty();
        }
        else
        {
            context.Errors.Should().NotBeEmpty();
        }
    }

    [Fact]
    public void MatchesExpression_WithNullValue_ShouldBypassValidation()
    {
        // Arrange
        var context = CreateMockContextForString("email", "email MATCHES '^.+@.+$'", null);

        // Act
        _validator.ExecuteAsync(context);

        // Assert
        context.Errors.Should().BeEmpty();
    }

    [Fact]
    public void MatchesExpression_WithInvalidRegex_ShouldPassValidation()
    {
        // Arrange — invalid regex pattern (unmatched parenthesis)
        var context = CreateMockContextForString("code", "code MATCHES '([invalid'", "anything");

        // Act
        _validator.ExecuteAsync(context);

        // Assert — invalid regex patterns should not block data
        context.Errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData("email MATCHES '^.+@.+$' AND email != ''", "user@test.com", true)]
    [InlineData("email MATCHES '^.+@.+$' AND email != ''", "invalid", false)]
    public void MatchesWithAndExpression_ShouldEvaluateCorrectly(string expression, string value, bool expected)
    {
        // Arrange
        var context = CreateMockContextForString("email", expression, value);

        // Act
        _validator.ExecuteAsync(context);

        // Assert
        if (expected)
        {
            context.Errors.Should().BeEmpty();
        }
        else
        {
            context.Errors.Should().NotBeEmpty();
        }
    }

    [Theory]
    [InlineData("age >= 18 AND age <= 65", 30, true)]
    [InlineData("age >= 18 AND age <= 65", 17, false)]
    [InlineData("age >= 18 AND age <= 65", 66, false)]
    public void RangeExpression_ShouldEvaluateCorrectly(string expression, int age, bool expected)
    {
        // Arrange
        var context = CreateMockContext("age", expression, age);

        // Act
        _validator.ExecuteAsync(context);

        // Assert
        if (expected)
        {
            context.Errors.Should().BeEmpty();
        }
        else
        {
            context.Errors.Should().NotBeEmpty();
        }
    }

    // ---- REST JsonElement regression (issue rest-jsonelement-defects, audit finding #3) ----
    // Over REST the field value arrives as a System.Text.Json.JsonElement. CheckValidator's
    // typed comparisons (`left is string`, MATCHES `fieldValue is string`) did not match a
    // JsonElement, so string/regex CHECK constraints were *silently bypassed* (returned valid)
    // — a data-integrity defect. Numeric checks happened to work via ToString() parsing.

    [Theory]
    [InlineData("active", true)]    // satisfies the constraint
    [InlineData("pending", true)]
    [InlineData("banned", false)]   // violates it — MUST be rejected, was silently bypassed
    public void StringEquality_WithJsonElementValue_ShouldEnforceConstraint(string value, bool expectedValid)
    {
        // Arrange — value as JsonElement, exactly like REST model binding produces
        var jsonValue = System.Text.Json.JsonSerializer.SerializeToElement(value);
        var context = CreateMockContextForString("status", "status = 'active' OR status = 'pending'", jsonValue);

        // Act
        _validator.ExecuteAsync(context);

        // Assert
        if (expectedValid)
            context.Errors.Should().BeEmpty();
        else
            context.Errors.Should().NotBeEmpty("string CHECK must be enforced even when the value is a JsonElement");
    }

    [Theory]
    [InlineData("user@example.com", true)]
    [InlineData("invalid-email", false)]   // violates regex — MUST be rejected, was silently bypassed
    public void MatchesExpression_WithJsonElementValue_ShouldEnforceConstraint(string value, bool expectedValid)
    {
        // Arrange
        var jsonValue = System.Text.Json.JsonSerializer.SerializeToElement(value);
        var context = CreateMockContextForString("email", "email MATCHES '^[^@]+@[^@]+\\.[^@]+$'", jsonValue);

        // Act
        _validator.ExecuteAsync(context);

        // Assert
        if (expectedValid)
            context.Errors.Should().BeEmpty();
        else
            context.Errors.Should().NotBeEmpty("regex CHECK must be enforced even when the value is a JsonElement");
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(-5, false)]
    public void NumericExpression_WithJsonElementValue_ShouldEnforceConstraint(int value, bool expectedValid)
    {
        // Arrange — guards against a regression in the (previously accidental) numeric path
        var jsonValue = System.Text.Json.JsonSerializer.SerializeToElement(value);
        var context = CreateMockContext("price", "price > 0", jsonValue);

        // Act
        _validator.ExecuteAsync(context);

        // Assert
        if (expectedValid)
            context.Errors.Should().BeEmpty();
        else
            context.Errors.Should().NotBeEmpty();
    }

    // ---- a CHECK is judged on the values the row will store, as the column's type reads them ----

    [Theory]
    [InlineData("price <= 100", MorphDataType.Decimal, "100.00000000000000001", false)]   // a double reads it as 100
    [InlineData("price <= 100", MorphDataType.Decimal, "100.00000000000000000", true)]
    [InlineData("price != 0", MorphDataType.Decimal, "0.00001", true)]                    // not 0, however close
    [InlineData("price = 0.1", MorphDataType.Decimal, "0.10005", false)]
    [InlineData("price < 9007199254740993", MorphDataType.BigInteger, "9007199254740993", false)]
    [InlineData("price > 0.5", MorphDataType.Decimal, "0.6", true)]
    [InlineData("done = true", MorphDataType.Boolean, "false", false)]
    [InlineData("done = true", MorphDataType.Boolean, "true", true)]
    [InlineData("code = '007'", MorphDataType.Text, "\"7\"", false)]                       // text, not a number
    [InlineData("code = '007'", MorphDataType.Text, "\"007\"", true)]
    [InlineData("due >= '2026-01-01'", MorphDataType.Date, "\"2025-12-31\"", false)]
    [InlineData("due >= '2026-01-01'", MorphDataType.Date, "\"2026-01-01\"", true)]
    [InlineData("at < '2026-01-01T00:00:00Z'", MorphDataType.DateTime, "\"2026-01-01T08:00:00+09:00\"", true)]
    [InlineData("at < '2026-01-01T00:00:00Z'", MorphDataType.DateTime, "\"2025-12-31T20:00:00-05:00\"", false)]
    [InlineData("due MATCHES '^2026-'", MorphDataType.Date, "\"2025-12-31\"", false)]      // a pattern reads the text
    [InlineData("due MATCHES '^2026-'", MorphDataType.Date, "\"2026-01-01\"", true)]
    [InlineData("ref MATCHES '^a'", MorphDataType.Uuid, "\"b0000000-0000-0000-0000-000000000000\"", false)]
    [InlineData("due > 'next'", MorphDataType.Date, "\"2026-01-01\"", false)]              // no date to compare with: text with text
    [InlineData("ref = 'none'", MorphDataType.Uuid, "\"b0000000-0000-0000-0000-000000000000\"", false)]
    public void ACheck_IsJudgedOnTheValueAsTheColumnStoresIt(string expression, MorphDataType type, string json, bool satisfied)
    {
        var column = expression.Split(' ')[0];
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var table = TypedTable((column, type, expression));

        var violations = CheckValidator.Violations(table, table.Columns, new Dictionary<string, object?> { [column] = document.RootElement.Clone() }, stored: null);

        violations.Any().Should().Be(!satisfied);
    }

    [Fact]
    public void ANumberInACheck_IsReadTheSameInEveryCulture()
    {
        var table = TypedTable(("price", MorphDataType.Decimal, "price < 0.5"));
        var before = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");

            CheckValidator.Violations(table, table.Columns, new Dictionary<string, object?> { ["price"] = 0.7m }, stored: null).Should().NotBeEmpty();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }
    }

    [Theory]
    [InlineData("\"2026-01-31\"", false)]
    [InlineData("\"2026-02-02\"", true)]
    public void AChangeToOneDate_IsComparedWithTheDateTheRowStores(string json, bool satisfied)
    {
        var table = TypedTable(("start_date", MorphDataType.Date, null), ("end_date", MorphDataType.Date, "end_date > start_date"));
        using var document = System.Text.Json.JsonDocument.Parse(json);

        // The stored row as the database hands it back: a date, not the text a request carries.
        var violations = CheckValidator.Violations(table, [table.Columns.ElementAt(1)],
            new Dictionary<string, object?> { ["end_date"] = document.RootElement.Clone() },
            new Dictionary<string, object?> { ["start_date"] = new DateOnly(2026, 2, 1), ["end_date"] = new DateOnly(2026, 3, 1) });

        violations.Any().Should().Be(!satisfied);
    }

    [Fact]
    public void TwoTextColumns_AreComparedAsText()
    {
        var table = TypedTable(("low", MorphDataType.Text, null), ("high", MorphDataType.Text, "high > low"));

        CheckValidator.Violations(table, [table.Columns.ElementAt(1)],
            new Dictionary<string, object?> { ["low"] = "9", ["high"] = "10" }, stored: null).Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("QTY > 0", 1, -1, false)]
    [InlineData("qty > 0", 1, -1, true)]
    [InlineData("qty > 0", -1, 1, false)]
    public void AFieldThatIsExactlyOneColumnsName_IsThatColumn_NotOneThatDiffersInCase(string check, int lower, int upper, bool satisfied)
    {
        // A table made before such names were refused can have both.
        var table = TypedTable(("qty", MorphDataType.Integer, check), ("QTY", MorphDataType.Integer, null));

        var violations = CheckValidator.Violations(table, [table.Columns.ElementAt(0)],
            new Dictionary<string, object?> { ["qty"] = lower }, new Dictionary<string, object?> { ["qty"] = 5, ["QTY"] = upper });

        violations.Any().Should().Be(!satisfied);
    }

    private static TableMetadata TypedTable(params (string Name, MorphDataType Type, string? Check)[] columns)
    {
        var tableId = Guid.NewGuid();
        return new TableMetadata
        {
            TableId = tableId,
            ProjectId = Guid.NewGuid(),
            LogicalName = "test_table",
            PhysicalName = "t_test",
            Columns = [.. columns.Select((c, index) => new ColumnMetadata
            {
                ColumnId = Guid.NewGuid(),
                TableId = tableId,
                LogicalName = c.Name,
                PhysicalName = $"c_{c.Name}",
                DataType = c.Type,
                NativeType = "unused",
                OrdinalPosition = index + 1,
                CheckExpression = c.Check,
                IsActive = true
            })],
            SchemaVersion = 1
        };
    }

    private static WriteContext CreateMockContextForString(string columnName, string checkExpression, object? value)
    {
        var column = new ColumnMetadata
        {
            ColumnId = Guid.NewGuid(),
            TableId = Guid.NewGuid(),
            LogicalName = columnName,
            PhysicalName = $"c_{columnName}",
            DataType = MorphDataType.Text,
            NativeType = "TEXT",
            OrdinalPosition = 1,
            CheckExpression = checkExpression,
            IsActive = true
        };

        var table = new TableMetadata
        {
            TableId = column.TableId,
            ProjectId = Guid.NewGuid(),
            LogicalName = "test_table",
            PhysicalName = "t_test",
            Columns = [column],
            SchemaVersion = 1
        };

        return new WriteContext
        {
            ProjectId = table.ProjectId,
            Table = table,
            OperationType = WriteOperationType.Insert,
            Data = new Dictionary<string, object?> { [columnName] = value },
            Options = new WriteOptions { ValidateCheck = true }
        };
    }

    private static WriteContext CreateMockContext(string columnName, string checkExpression, object? value)
    {
        var column = new ColumnMetadata
        {
            ColumnId = Guid.NewGuid(),
            TableId = Guid.NewGuid(),
            LogicalName = columnName,
            PhysicalName = $"c_{columnName}",
            DataType = MorphDataType.Integer,
            NativeType = "INTEGER",
            OrdinalPosition = 1,
            CheckExpression = checkExpression,
            IsActive = true
        };

        var table = new TableMetadata
        {
            TableId = column.TableId,
            ProjectId = Guid.NewGuid(),
            LogicalName = "test_table",
            PhysicalName = "t_test",
            Columns = [column],
            SchemaVersion = 1
        };

        return new WriteContext
        {
            ProjectId = table.ProjectId,
            Table = table,
            OperationType = WriteOperationType.Insert,
            Data = new Dictionary<string, object?> { [columnName] = value },
            Options = new WriteOptions { ValidateCheck = true }
        };
    }

    private static WriteContext CreateMockContextWithMultipleFields(
        string primaryColumn,
        string checkExpression,
        object? primaryValue,
        Dictionary<string, object?> allData)
    {
        var tableId = Guid.NewGuid();
        var projectId = Guid.NewGuid();

        var columns = allData.Keys.Select((name, index) => new ColumnMetadata
        {
            ColumnId = Guid.NewGuid(),
            TableId = tableId,
            LogicalName = name,
            PhysicalName = $"c_{name}",
            DataType = MorphDataType.Integer,
            NativeType = "INTEGER",
            OrdinalPosition = index + 1,
            CheckExpression = name == primaryColumn ? checkExpression : null,
            IsActive = true
        }).ToList();

        var table = new TableMetadata
        {
            TableId = tableId,
            ProjectId = projectId,
            LogicalName = "test_table",
            PhysicalName = "t_test",
            Columns = columns,
            SchemaVersion = 1
        };

        return new WriteContext
        {
            ProjectId = projectId,
            Table = table,
            OperationType = WriteOperationType.Insert,
            Data = allData,
            Options = new WriteOptions { ValidateCheck = true }
        };
    }
}
