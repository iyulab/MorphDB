using MorphDB.Core.Models;
using MorphDB.Npgsql.Infrastructure;

namespace MorphDB.Tests.Unit;

public class TypeMapperTests
{
    [Theory]
    [InlineData(MorphDataType.Integer, MorphDataType.BigInteger, true)]
    [InlineData(MorphDataType.Integer, MorphDataType.Decimal, true)]
    [InlineData(MorphDataType.BigInteger, MorphDataType.Decimal, true)]
    [InlineData(MorphDataType.Date, MorphDataType.DateTime, true)]
    [InlineData(MorphDataType.Integer, MorphDataType.Text, true)]
    [InlineData(MorphDataType.Boolean, MorphDataType.Text, true)]
    [InlineData(MorphDataType.Text, MorphDataType.Text, true)]
    public void IsTypeCastSafe_SafeConversions_ReturnsTrue(
        MorphDataType from, MorphDataType to, bool expected)
    {
        TypeMapper.IsTypeCastSafe(from, to).Should().Be(expected);
    }

    [Theory]
    [InlineData(MorphDataType.Text, MorphDataType.Integer)]
    [InlineData(MorphDataType.BigInteger, MorphDataType.Integer)]
    [InlineData(MorphDataType.DateTime, MorphDataType.Date)]
    [InlineData(MorphDataType.Boolean, MorphDataType.Integer)]
    [InlineData(MorphDataType.Json, MorphDataType.Integer)]
    public void IsTypeCastSafe_UnsafeConversions_ReturnsFalse(
        MorphDataType from, MorphDataType to)
    {
        TypeMapper.IsTypeCastSafe(from, to).Should().BeFalse();
    }

    [Fact]
    public void IsTypeCastSafe_SameType_ReturnsTrue()
    {
        TypeMapper.IsTypeCastSafe(MorphDataType.Integer, MorphDataType.Integer).Should().BeTrue();
    }

    [Fact]
    public void IsTypeCastSafe_SameNativeType_ReturnsTrue()
    {
        // Text and Email both map to "text" native type
        TypeMapper.IsTypeCastSafe(MorphDataType.Text, MorphDataType.Email).Should().BeTrue();
    }

    [Fact]
    public void ToNativeType_Attachment_ReturnsJsonb()
    {
        TypeMapper.ToNativeType(MorphDataType.Attachment).Should().Be("jsonb");
    }

    [Fact]
    public void GetRecommendedIndexType_Attachment_ReturnsGIN()
    {
        TypeMapper.GetRecommendedIndexType(MorphDataType.Attachment).Should().Be(IndexType.GIN);
    }

    [Theory]
    [InlineData(MorphDataType.Json)]
    [InlineData(MorphDataType.Array)]
    public void ToDbValue_refuses_a_json_value_holding_half_a_surrogate_pair_as_a_value_it_cannot_read(MorphDataType type)
    {
        using var document = System.Text.Json.JsonDocument.Parse("""[{"note":"x\ud800"}]""");

        var convert = () => TypeMapper.ToDbValue(document.RootElement, type);

        convert.Should().Throw<FormatException>();
        TypeMapper.TryToDbValue(document.RootElement, type, out _).Should().BeFalse();
    }
}
