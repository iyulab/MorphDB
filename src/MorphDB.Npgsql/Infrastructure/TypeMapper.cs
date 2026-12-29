using System.Text.Json;
using MorphDB.Core.Infrastructure;
using MorphDB.Core.Models;

namespace MorphDB.Npgsql.Infrastructure;

/// <summary>
/// Maps MorphDB logical types to PostgreSQL native types.
/// </summary>
public static class TypeMapper
{
    /// <summary>
    /// Gets the PostgreSQL native type for a MorphDB data type.
    /// </summary>
    public static string ToNativeType(MorphDataType dataType) => dataType switch
    {
        MorphDataType.Text => "text",
        MorphDataType.LongText => "text",
        MorphDataType.Integer => "integer",
        MorphDataType.BigInteger => "bigint",
        MorphDataType.Decimal => "numeric",
        MorphDataType.Boolean => "boolean",
        MorphDataType.Date => "date",
        MorphDataType.DateTime => "timestamptz",
        MorphDataType.Time => "time",
        MorphDataType.Uuid => "uuid",
        MorphDataType.Json => "jsonb",
        MorphDataType.Array => "jsonb",
        MorphDataType.Email => "text",
        MorphDataType.Url => "text",
        MorphDataType.Phone => "text",
        MorphDataType.SingleSelect => "text",
        MorphDataType.MultiSelect => "jsonb",
        MorphDataType.Relation => "uuid",
        MorphDataType.Rollup => "jsonb",
        MorphDataType.Formula => "text", // Stored as generated column
        MorphDataType.Attachment => "jsonb",
        MorphDataType.CreatedTime => "timestamptz",
        MorphDataType.ModifiedTime => "timestamptz",
        MorphDataType.CreatedBy => "uuid",
        MorphDataType.ModifiedBy => "uuid",
        // Named, and still refused. Calling these unknown told the caller to check for a typo in a
        // value that is spelled correctly and parses: the vocabulary has these members and the store
        // has no type to give them. Saying which of the two it is costs one arm and saves the caller
        // a search that cannot end.
        MorphDataType.Lookup or MorphDataType.Computed => throw new ArgumentOutOfRangeException(
            nameof(dataType),
            dataType,
            $"'{dataType}' is a declared but unimplemented data type: no column can be created with " +
            "it. Choose a type the store can materialize."),

        _ => throw new ArgumentOutOfRangeException(nameof(dataType), dataType, "Unknown data type")
    };

    /// <summary>
    /// Gets the default value expression for system columns.
    /// </summary>
    public static string? GetDefaultExpression(MorphDataType dataType) => dataType switch
    {
        MorphDataType.CreatedTime => "now()",
        MorphDataType.ModifiedTime => "now()",
        _ => null
    };

    /// <summary>
    /// Checks if the type requires special index handling (e.g., GIN for JSONB).
    /// </summary>
    public static IndexType GetRecommendedIndexType(MorphDataType dataType) => dataType switch
    {
        MorphDataType.Json => IndexType.GIN,
        MorphDataType.Array => IndexType.GIN,
        MorphDataType.MultiSelect => IndexType.GIN,
        MorphDataType.Attachment => IndexType.GIN,
        _ => IndexType.BTree
    };

    /// <summary>
    /// Checks if the data type maps to PostgreSQL jsonb.
    /// Used to append ::jsonb casts to SQL parameters.
    /// </summary>
    public static bool IsJsonbType(MorphDataType dataType) => dataType switch
    {
        MorphDataType.Json or MorphDataType.Array or MorphDataType.MultiSelect
            or MorphDataType.Attachment or MorphDataType.Rollup => true,
        _ => false
    };

    /// <summary>
    /// Checks if a type change from one MorphDataType to another can be safely cast in PostgreSQL.
    /// Returns true if the conversion is safe (no data loss expected).
    /// </summary>
    public static bool IsTypeCastSafe(MorphDataType fromType, MorphDataType toType)
    {
        if (fromType == toType)
            return true;

        var from = ToNativeType(fromType);
        var to = ToNativeType(toType);

        if (from == to)
            return true;

        // Safe widening conversions
        return (from, to) switch
        {
            // Integer widening
            ("integer", "bigint") => true,
            ("integer", "numeric") => true,
            ("bigint", "numeric") => true,

            // Any scalar to text is safe
            (_, "text") => true,

            // Date/time conversions
            ("date", "timestamptz") => true,

            // Everything else is potentially unsafe
            _ => false
        };
    }

    /// <summary>
    /// Converts a .NET value to a PostgreSQL-compatible value.
    /// </summary>
    /// <remarks>
    /// Returns null as-is rather than DBNull.Value because Dapper handles null correctly
    /// when using ExpandoObject parameters.
    /// </remarks>
    public static object? ToDbValue(object? value, MorphDataType dataType)
    {
        if (value is null)
            return null;

        // Handle JsonElement from System.Text.Json deserialization
        if (value is JsonElement jsonElement)
        {
            value = ConvertJsonElement(jsonElement, dataType);
            if (value is null)
                return null;
        }

        return dataType switch
        {
            MorphDataType.Json or MorphDataType.Array or MorphDataType.MultiSelect or MorphDataType.Attachment
                => ToJsonText(value),
            // A person's id arrives as text -- the subject of a token, an in-process caller's value -- and
            // binds as text, which PostgreSQL refuses for a uuid column: every write by a token's subject
            // to a table with audit fields failed with a type error that named no column. Read it as the
            // uuid it is, and refuse by name (FormatException) one that is not.
            MorphDataType.Uuid or MorphDataType.CreatedBy or MorphDataType.ModifiedBy when value is string text
                => Guid.Parse(text, System.Globalization.CultureInfo.InvariantCulture),
            _ => value
        };
    }

    // JSON lets a string hold half of a surrogate pair as an escape (\ud800 with no low half). The parser accepts
    // it and writing the value out is where it is refused -- as a JsonException, which no caller of ToDbValue
    // reads as «this value cannot be read as the column's type». It is one: no text holds it, and jsonb refuses it.
    private static string ToJsonText(object value)
    {
        try
        {
            return JsonSerializer.Serialize(value);
        }
        catch (JsonException e) when (e.InnerException is InvalidOperationException)
        {
            throw new FormatException("The JSON value holds text that cannot be written out.", e);
        }
    }

    /// <summary>
    /// <see cref="ToDbValue"/>, for a step that reads a value the type check has already judged: a value that
    /// cannot be read as the column's type has its error, and the step has nothing to look up for it.
    /// </summary>
    public static bool TryToDbValue(object? value, MorphDataType dataType, out object? dbValue)
    {
        try
        {
            dbValue = ToDbValue(value, dataType);
            return true;
        }
        catch (Exception e) when (e is FormatException or InvalidOperationException or InvalidCastException or OverflowException)
        {
            dbValue = null;
            return false;
        }
    }

    /// <summary>
    /// Converts a JsonElement to the appropriate .NET type based on the MorphDataType.
    /// </summary>
    private static object? ConvertJsonElement(JsonElement element, MorphDataType dataType)
    {
        if (element.ValueKind == JsonValueKind.Null)
            return null;

        return dataType switch
        {
            MorphDataType.Text or MorphDataType.LongText or MorphDataType.Email or
            MorphDataType.Url or MorphDataType.Phone or MorphDataType.SingleSelect or MorphDataType.Formula
                => element.GetString(),

            MorphDataType.Integer => element.TryGetInt32(out var intVal) ? intVal : element.GetInt64(),

            MorphDataType.BigInteger => element.GetInt64(),

            MorphDataType.Decimal => ExactDecimal(element),

            MorphDataType.Boolean => element.GetBoolean(),

            // An instant without an offset is UTC, as a filter and a CHECK read it (ColumnValues, CheckOperand).
            MorphDataType.DateTime or MorphDataType.CreatedTime or MorphDataType.ModifiedTime => Utc(element),

            // The day and the time of day are those written, or the UTC ones of a value that carries an offset. The kind is
            // left off so that the value binds without a zone.
            MorphDataType.Date or MorphDataType.Time => DateTime.SpecifyKind(Utc(element), DateTimeKind.Unspecified),

            MorphDataType.Uuid or MorphDataType.Relation or MorphDataType.CreatedBy or MorphDataType.ModifiedBy
                => element.ValueKind == JsonValueKind.String ? Guid.Parse(element.GetString()!) : element.GetGuid(),

            MorphDataType.Json or MorphDataType.Array or MorphDataType.MultiSelect or
            MorphDataType.Attachment or MorphDataType.Rollup
                => element, // Return JsonElement as-is; will be serialized in the switch above

            _ => element.ValueKind switch
            {
                JsonValueKind.String => element.GetString(),
                JsonValueKind.Number => element.TryGetInt64(out var l) ? l : ExactDecimal(element),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => element.GetRawText()
            }
        };
    }

    private static DateTime Utc(JsonElement element) => DateTime.Parse(
        element.GetString()!,
        System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);

    /// <summary>
    /// The number as a decimal, when a decimal holds it as written. One it would have to round -- more
    /// digits than it keeps, or smaller than its smallest step -- is refused: stored rounded, the row
    /// read back would not be the row that was written.
    /// </summary>
    /// <exception cref="FormatException">The number is not one a decimal holds exactly.</exception>
    /// <exception cref="InvalidOperationException">The value is not a JSON number.</exception>
    private static decimal ExactDecimal(JsonElement element) =>
        element.ValueKind != JsonValueKind.Number
            ? element.GetDecimal()
            : ExactNumber.TryRead(element, out var value)
                ? value
                : throw new FormatException($"'{element.GetRawText()}' has more digits than a decimal value keeps.");

    /// <summary>
    /// Converts a database value to a .NET value.
    /// </summary>
    public static object? FromDbValue(object? value, MorphDataType dataType)
    {
        if (value is null or DBNull)
            return null;

        return dataType switch
        {
            MorphDataType.Json or MorphDataType.Array or MorphDataType.MultiSelect or MorphDataType.Attachment
                when value is string json => System.Text.Json.JsonSerializer.Deserialize<object>(json),
            _ => value
        };
    }
}
