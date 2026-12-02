using System.Globalization;
using System.Net;
using System.Numerics;
using ClickHouse.Driver;
using ClickHouse.Driver.Numerics;
using Databy.Reports.Catalog;
using Databy.Reports.Providers.ClickHouse;
using Databy.Reports.Services;

namespace Tests.Unit;

[Trait("Category", "T1")]
public sealed class ClickHouseFormattingTests
{
    private static readonly ClickHouseValueFormatter Formatter = new("Europe/Moscow");

    [Theory]
    [InlineData("Date", "2026-10-07")]
    [InlineData("Date32", "2026-10-07")]
    public void Ch01_DateTypesUseIsoDate(string type, string expected)
    {
        var value = new DateTime(2026, 10, 7, 15, 30, 0, DateTimeKind.Utc);

        Assert.Equal(expected, Formatter.Format(type, value));
    }

    [Fact]
    public void Ch02_DateTimeWithoutZoneIsConvertedToServerZone()
    {
        var value = new DateTime(2026, 10, 7, 9, 34, 56, DateTimeKind.Utc);

        Assert.Equal("2026-10-07 12:34:56", Formatter.Format("DateTime", value));
    }

    [Fact]
    public void Ch03_DateTimeWithExplicitZoneIsNotConverted()
    {
        var value = new DateTime(2026, 10, 7, 12, 34, 56, DateTimeKind.Unspecified);

        Assert.Equal("2026-10-07 12:34:56", Formatter.Format("DateTime('Europe/Moscow')", value));
        Assert.Equal("2026-10-07 12:34:56", Formatter.Format("DateTime('UTC')", value));
    }

    [Fact]
    public void Ch04_DateTime64KeepsServerPrecision()
    {
        var value = new DateTime(2026, 10, 7, 9, 34, 56, 789, DateTimeKind.Utc);

        Assert.Equal("2026-10-07 12:34:56.789", Formatter.Format("DateTime64(3)", value));
        Assert.Equal("2026-10-07 12:34:56.789000",
            Formatter.Format("DateTime64(6)", value));
        Assert.Equal("2026-10-07 12:34:56.789",
            Formatter.Format("DateTime64(3, 'Europe/Moscow')",
                new DateTime(2026, 10, 7, 12, 34, 56, 789, DateTimeKind.Unspecified)));
    }

    [Fact]
    public void Ch05_UnknownServerTimeZoneFailsOnlyWhenConversionIsNeeded()
    {
        var formatter = new ClickHouseValueFormatter("Mars/Olympus");
        var utc = new DateTime(2026, 10, 7, 9, 34, 56, DateTimeKind.Utc);

        var exception = Assert.Throws<InvalidOperationException>(() => formatter.Format("DateTime", utc));
        Assert.Contains("Mars/Olympus", exception.Message);

        Assert.Equal("2026-10-07 12:34:56",
            formatter.Format("DateTime('Europe/Moscow')",
                new DateTime(2026, 10, 7, 12, 34, 56, DateTimeKind.Unspecified)));
    }

    [Fact]
    public void Ch06_DecimalAndFloatUseInvariantFormatting()
    {
        var large = new ClickHouseDecimal(
            BigInteger.Parse("12345678901234567890123456789012345678", CultureInfo.InvariantCulture), 10);

        Assert.Equal("1234567890123456789012345678.9012345678",
            Formatter.Format("Decimal(38, 10)", large));
        Assert.Equal("1234.50", Formatter.Format("Decimal(18, 2)", new ClickHouseDecimal(1234.50m)));
        Assert.Equal("1.5", Formatter.Format("Float64", 1.5d));
        Assert.Equal("0.1", Formatter.Format("Float32", 0.1f));
    }

    [Fact]
    public void Ch07_Int128AndUInt256BecomeDecimalStrings()
    {
        var signed = BigInteger.Parse(
            "-170141183460469231731687303715884105728", CultureInfo.InvariantCulture);
        var unsigned = BigInteger.Parse(
            "115792089237316195423570985008687907853269984665640564039457584007913129639935",
            CultureInfo.InvariantCulture);

        Assert.Equal("-170141183460469231731687303715884105728",
            Formatter.Format("Int128", signed));
        Assert.Equal(
            "115792089237316195423570985008687907853269984665640564039457584007913129639935",
            Formatter.Format("UInt256", unsigned));
    }

    [Fact]
    public void Ch08_NullableNullLowCardinalityEnumAndFixedString()
    {
        Assert.Equal("", Formatter.Format("Nullable(String)", null));
        Assert.Equal("beta", Formatter.Format("LowCardinality(String)", "beta"));
        Assert.Equal("beta", Formatter.Format("Enum8('alpha' = 1, 'beta' = 2)", "beta"));
        Assert.Equal("beta",
            Formatter.Format("LowCardinality(Enum8('alpha' = 1, 'beta' = 2))", "beta"));
        Assert.Equal("ab", Formatter.Format("FixedString(4)", "ab\0\0"));
    }

    [Fact]
    public void Ch09_ScalarTypes()
    {
        var guid = Guid.Parse("123e4567-e89b-12d3-a456-426614174000");

        Assert.Equal("True", Formatter.Format("Bool", true));
        Assert.Equal("False", Formatter.Format("Bool", false));
        Assert.Equal("123e4567-e89b-12d3-a456-426614174000", Formatter.Format("UUID", guid));
        Assert.Equal("192.168.1.1", Formatter.Format("IPv4", IPAddress.Parse("192.168.1.1")));
        Assert.Equal("2001:db8::1", Formatter.Format("IPv6", IPAddress.Parse("2001:db8::1")));
        Assert.Equal("text", Formatter.Format("String", "text"));
    }

    [Fact]
    public void Ch10_CompositeTypesBecomeJson()
    {
        Assert.Equal("[1,2,3]", Formatter.Format("Array(Int32)", new[] { 1, 2, 3 }));
        Assert.Equal("{\"a\":1,\"b\":2}", Formatter.Format("Map(String, Int32)",
            new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 }));
        Assert.Equal("[7,\"t\"]", Formatter.Format("Tuple(Int32, String)",
            System.Tuple.Create(7, "t")));
    }

    [Fact]
    public void Ch11_UnsupportedTypeThrowsWithTypeName()
    {
        var exception = Assert.Throws<NotSupportedException>(
            () => Formatter.Format("AggregateFunction(sum, UInt64)", 1));

        Assert.Contains("AggregateFunction", exception.Message);
    }

    [Fact]
    public void Ch12_PreviewTypes()
    {
        Assert.Equal(typeof(DateOnly), Formatter.PreviewType("Date"));
        Assert.Equal(typeof(DateOnly), Formatter.PreviewType("Nullable(Date32)"));
        Assert.Equal(typeof(DateTime), Formatter.PreviewType("DateTime64(3, 'Europe/Moscow')"));
        Assert.Equal(typeof(decimal), Formatter.PreviewType("Decimal(18, 2)"));
        Assert.Equal(typeof(string), Formatter.PreviewType("Decimal(38, 10)"));
        Assert.Equal(typeof(long), Formatter.PreviewType("Int64"));
        Assert.Equal(typeof(ulong), Formatter.PreviewType("UInt64"));
        Assert.Equal(typeof(string), Formatter.PreviewType("Int128"));
        Assert.Equal(typeof(string), Formatter.PreviewType("UInt256"));
        Assert.Equal(typeof(bool), Formatter.PreviewType("Bool"));
        Assert.Equal(typeof(string), Formatter.PreviewType("FixedString(4)"));
        Assert.Equal(typeof(string), Formatter.PreviewType("Array(Int32)"));
    }

    [Fact]
    public void Ch13_PreviewValuesFollowFormattingRules()
    {
        var date = new DateTime(2026, 10, 7, 0, 0, 0, DateTimeKind.Utc);

        Assert.Equal(new DateOnly(2026, 10, 7), Formatter.ToPreviewValue("Date", date));
        Assert.Equal(new DateTime(2026, 10, 7, 12, 34, 56),
            Formatter.ToPreviewValue("DateTime",
                new DateTime(2026, 10, 7, 9, 34, 56, DateTimeKind.Utc)));
        Assert.Equal(12.5m, Formatter.ToPreviewValue("Decimal(18, 2)", new ClickHouseDecimal(12.5m)));
        Assert.Equal("115792089237316195423570985008687907853269984665640564039457584007913129639935",
            Formatter.ToPreviewValue("UInt256", BigInteger.Parse(
                "115792089237316195423570985008687907853269984665640564039457584007913129639935",
                CultureInfo.InvariantCulture)));
        Assert.Equal("[1,2]", Formatter.ToPreviewValue("Array(Int32)", new[] { 1, 2 }));
    }
}
