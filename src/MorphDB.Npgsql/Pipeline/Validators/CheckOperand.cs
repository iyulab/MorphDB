using System.Globalization;
using System.Text.Json;
using MorphDB.Core.Infrastructure;
using MorphDB.Core.Models;
using MorphDB.Npgsql.Infrastructure;

namespace MorphDB.Npgsql.Pipeline.Validators;

/// <summary>
/// One side of a CHECK comparison: a value read as its column's type reads it. A number is a decimal with every digit
/// it was written with, a date is a date whether the request wrote it as text or the row stores it, and text stays text
/// however much it looks like a number. A value the type cannot read is kept as it came; the type check has its error.
/// </summary>
/// <param name="Value">The value, never null.</param>
/// <param name="Type">The type of the column the value belongs to, or is compared with; null when no column names it.</param>
/// <param name="Written">
/// The text the value came as, or null when it did not come as text. A pattern reads it, and so does a comparison the
/// types cannot make: a date compared with a word is still two pieces of text.
/// </param>
internal sealed record CheckOperand(object Value, MorphDataType? Type, string? Written = null)
{
    /// <summary>The operand for a field's value, or null when there is no value.</summary>
    public static CheckOperand? Of(object? raw, MorphDataType? type)
    {
        var value = raw is JsonElement element ? Unwrap(element) : raw;
        return value is null or DBNull ? null : new CheckOperand(Typed(value, type) ?? value, type, value as string);
    }

    /// <summary>
    /// The operand for a literal an expression writes, read as the type of the column it is compared with; null for
    /// <c>null</c>, a comparison with which says nothing.
    /// </summary>
    public static CheckOperand? Literal(string text, MorphDataType? type)
    {
        if (text.Length >= 2 && text[0] == text[^1] && text[0] is '\'' or '"')
        {
            var quoted = text[1..^1];
            return new CheckOperand(Typed(quoted, type) ?? quoted, type, quoted);
        }

        if (text.Equals("null", StringComparison.OrdinalIgnoreCase))
            return null;

        object value = bool.TryParse(text, out var flag) ? flag : Number(text) ?? text;
        return new CheckOperand(value, type);
    }

    /// <summary>
    /// Whether <paramref name="left"/> <paramref name="op"/> <paramref name="right"/> holds. Values their types cannot
    /// compare are compared as the text they came as; when one of them did not come as text, they satisfy it: the
    /// evaluator refuses only what it can show is broken.
    /// </summary>
    public static bool Satisfies(CheckOperand left, string op, CheckOperand right)
    {
        if ((Compare(left.Value, right.Value) ?? CompareWritten(left, right)) is not { } order)
            return true;

        return op switch
        {
            ">" => order > 0,
            ">=" => order >= 0,
            "<" => order < 0,
            "<=" => order <= 0,
            "=" or "==" => order == 0,
            "!=" or "<>" => order != 0,
            _ => true
        };
    }

    /// <summary>
    /// Whether a literal an expression writes can be read as <paramref name="type"/> reads its values — the declaration
    /// gate's question. A literal the type cannot read leaves the comparison to the text it came as, which a value of
    /// that type does not have, so the comparison holds for every value. Text needs quotes: unquoted it is a number or a
    /// word, and text is compared as text. <c>null</c> is never readable: a comparison with it says nothing.
    /// </summary>
    public static bool Reads(MorphDataType type, string literal)
    {
        if (literal.Length >= 2 && literal[0] == literal[^1] && literal[0] is '\'' or '"')
        {
            var quoted = literal[1..^1];
            return FamilyOf(type) switch
            {
                OperandFamily.Text => true,
                OperandFamily.None => false,
                _ => Typed(quoted, type) is not null
            };
        }

        return FamilyOf(type) switch
        {
            OperandFamily.Number => Number(literal) is not null,
            OperandFamily.Boolean => bool.TryParse(literal, out _),
            _ => false
        };
    }

    /// <summary>Whether values of the two types are compared as values: both numbers, both moments, both text and so on.</summary>
    public static bool Compares(MorphDataType left, MorphDataType right) =>
        FamilyOf(left) is var family && family != OperandFamily.None && family == FamilyOf(right);

    /// <summary>Whether a value of <paramref name="type"/> is text a pattern (<c>MATCHES</c>) can read, stored or written.</summary>
    public static bool IsText(MorphDataType type) => FamilyOf(type) == OperandFamily.Text;

    private enum OperandFamily { None, Number, Boolean, Moment, Time, Identifier, Text }

    private static OperandFamily FamilyOf(MorphDataType type) => type switch
    {
        MorphDataType.Integer or MorphDataType.BigInteger or MorphDataType.Decimal => OperandFamily.Number,
        MorphDataType.Boolean => OperandFamily.Boolean,
        MorphDataType.Date or MorphDataType.DateTime or MorphDataType.CreatedTime or MorphDataType.ModifiedTime => OperandFamily.Moment,
        MorphDataType.Time => OperandFamily.Time,
        MorphDataType.Uuid or MorphDataType.Relation or MorphDataType.CreatedBy or MorphDataType.ModifiedBy => OperandFamily.Identifier,
        MorphDataType.Text or MorphDataType.LongText or MorphDataType.Email or MorphDataType.Url or MorphDataType.Phone
            or MorphDataType.SingleSelect => OperandFamily.Text,
        _ => OperandFamily.None
    };

    private static int? Compare(object left, object right) => (left, right) switch
    {
        (string a, string b) => string.CompareOrdinal(a, b),
        (decimal a, decimal b) => a.CompareTo(b),
        (double or decimal, double or decimal) => Convert.ToDouble(left, CultureInfo.InvariantCulture)
            .CompareTo(Convert.ToDouble(right, CultureInfo.InvariantCulture)),
        // A text column compared with a number the expression writes without quotes: read the text as one.
        (string a, decimal or double) => Number(a) is { } n ? Compare(n, right) : null,
        (decimal or double, string b) => Number(b) is { } n ? Compare(left, n) : null,
        (DateOnly a, DateOnly b) => a.CompareTo(b),
        (DateTimeOffset a, DateTimeOffset b) => a.CompareTo(b),
        (DateOnly a, DateTimeOffset b) => Midnight(a).CompareTo(b),
        (DateTimeOffset a, DateOnly b) => a.CompareTo(Midnight(b)),
        (TimeSpan a, TimeSpan b) => a.CompareTo(b),
        (bool a, bool b) => a.CompareTo(b),
        (Guid a, Guid b) => a.CompareTo(b),
        _ => null
    };

    private static int? CompareWritten(CheckOperand left, CheckOperand right) =>
        left.Written is { } a && right.Written is { } b ? string.CompareOrdinal(a, b) : null;

    private static DateTimeOffset Midnight(DateOnly date) => new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private static object? Unwrap(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Number => ExactNumber.TryRead(element, out var exact) ? exact : element.GetDouble(),
        _ => JsonValueConverter.ToClrValue(element)
    };

    /// <summary>The value as the column's type, or null when the type does not read it.</summary>
    private static object? Typed(object value, MorphDataType? type) => type switch
    {
        MorphDataType.Integer or MorphDataType.BigInteger or MorphDataType.Decimal => Number(value),
        MorphDataType.Boolean => value is string text && bool.TryParse(text, out var flag) ? flag : null,
        MorphDataType.Date => Moment(value) is { } moment ? DateOnly.FromDateTime(moment) : null,
        MorphDataType.DateTime or MorphDataType.CreatedTime or MorphDataType.ModifiedTime => Instant(value),
        MorphDataType.Time => value switch
        {
            TimeOnly time => time.ToTimeSpan(),
            string text when TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var span) => span,
            _ => Moment(value)?.TimeOfDay
        },
        MorphDataType.Uuid or MorphDataType.Relation or MorphDataType.CreatedBy or MorphDataType.ModifiedBy
            => value is string text && Guid.TryParse(text, out var id) ? id : null,
        // No column names it: the shape it came in decides.
        null => Number(value is string ? null : value),
        _ => null
    };

    private static object? Number(object? value) => value switch
    {
        decimal m => m,
        int i => (decimal)i,
        long l => (decimal)l,
        short s => (decimal)s,
        byte b => (decimal)b,
        double d => Math.Abs(d) < (double)decimal.MaxValue ? ExactNumber.FromDouble(d) : d,
        float f => Math.Abs(f) < (float)decimal.MaxValue ? ExactNumber.FromSingle(f) : (double)f,
        string text => decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var exact) ? exact
            : double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var wide) ? wide : null,
        _ => null
    };

    /// <summary>A date or a time as the write path reads it from text, or as the database hands it back.</summary>
    private static DateTime? Moment(object value) => value switch
    {
        DateTime moment => moment,
        DateOnly date => date.ToDateTime(TimeOnly.MinValue),
        DateTimeOffset offset => offset.DateTime,
        string text when DateTime.TryParse(text, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null
    };

    private static object? Instant(object value) => value switch
    {
        DateTimeOffset offset => offset,
        DateTime { Kind: DateTimeKind.Unspecified } moment => new DateTimeOffset(moment, TimeSpan.Zero),
        DateTime moment => new DateTimeOffset(moment.ToUniversalTime(), TimeSpan.Zero),
        string text when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) => parsed,
        _ => null
    };
}
