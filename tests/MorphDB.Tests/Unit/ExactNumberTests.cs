using System.Text.Json;
using MorphDB.Core.Infrastructure;

namespace MorphDB.Tests.Unit;

/// <summary>
/// A number is read only when the decimal that was read is worth exactly the number as written. The
/// platform's parsers round what a decimal cannot hold and report success, so a reading that
/// succeeded is compared with what was written before it is used.
/// </summary>
public class ExactNumberTests
{
    [Theory]
    [InlineData("0", "0")]
    [InlineData("-0", "0")]
    [InlineData("0.10", "0.1")]
    [InlineData("1000", "1000")]
    [InlineData("1000.00", "1000")]
    [InlineData("1e3", "1000")]
    [InlineData("1E+3", "1000")]
    [InlineData("-12.5e-1", "-1.25")]
    [InlineData("0e-40", "0")]
    [InlineData("1e-28", "0.0000000000000000000000000001")]
    [InlineData("0.1234567890123456789012345678", "0.1234567890123456789012345678")]
    [InlineData("79228162514264337593543950335", "79228162514264337593543950335")]
    [InlineData("1.00000000000000000000000000000000", "1")]
    public void A_number_a_decimal_holds_is_read_however_it_is_spelled(string written, string worth)
    {
        var expected = decimal.Parse(worth, System.Globalization.CultureInfo.InvariantCulture);

        ExactNumber.TryParse(written, out var parsed).Should().BeTrue(written);
        parsed.Should().Be(expected);

        ExactNumber.TryRead(JsonElement.Parse(written), out var read).Should().BeTrue(written);
        read.Should().Be(expected);
    }

    [Theory]
    [InlineData("1e-30")]
    [InlineData("0.00000000000000000000000000001")]
    [InlineData("9.9999999999999999999999999999")]
    [InlineData("0.12345678901234567890123456789")]
    [InlineData("123456789012345678901234567890.5")]
    [InlineData("79228162514264337593543950336")]
    [InlineData("1e400")]
    public void A_number_a_decimal_would_round_or_cannot_hold_is_not_read(string written)
    {
        ExactNumber.TryParse(written, out _).Should().BeFalse(written);
        ExactNumber.TryRead(JsonElement.Parse(written), out _).Should().BeFalse(written);
    }

    [Theory]
    [InlineData("1,5")]
    [InlineData("1,000")]
    [InlineData("ten")]
    [InlineData("")]
    [InlineData("(5)")]
    [InlineData("5-")]
    public void Text_that_is_not_a_plainly_written_number_is_not_read(string written) =>
        ExactNumber.TryParse(written, out _).Should().BeFalse(written);

    // A cast from double keeps 15 significant digits on .NET 10 and every binary digit on .NET 11; the value a
    // double stands for is its shortest round-trip text, on any runtime.
    [Theory]
    [InlineData(0.1, "0.1")]
    [InlineData(0.6, "0.6")]
    [InlineData(-2.5, "-2.5")]
    [InlineData(1e-5, "0.00001")]
    [InlineData(123456789.125, "123456789.125")]
    public void A_double_stands_for_its_shortest_round_trip_text(double value, string worth) =>
        Assert.Equal(decimal.Parse(worth, System.Globalization.CultureInfo.InvariantCulture), ExactNumber.FromDouble(value));

    [Fact]
    public void A_float_stands_for_its_own_shortest_text_not_the_double_it_widens_to() =>
        Assert.Equal(0.1m, ExactNumber.FromSingle(0.1f));

    [Fact]
    public void A_double_that_is_not_a_number_is_refused() =>
        Assert.Throws<FormatException>(() => ExactNumber.FromDouble(double.NaN));
}
