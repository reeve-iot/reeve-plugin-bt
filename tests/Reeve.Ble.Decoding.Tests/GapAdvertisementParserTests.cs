using AwesomeAssertions;
using Xunit;

namespace Reeve.Ble.Decoding.Tests;

public class GapAdvertisementParserTests
{
    [Fact]
    public void Parse_ExtractsServiceData16_ManufacturerData_AndCompleteLocalName()
    {
        var gap = new byte[]
        {
            0x02, 0x01, 0x06,
            0x03, 0x09, 0x41, 0x42,
            0x06, 0x16, 0x95, 0xFE, 0x01, 0x02, 0x03,
            0x05, 0xFF, 0x99, 0x04, 0x0A, 0x0B
        };

        var result = GapAdvertisementParser.Parse(gap);

        result.LocalName.Should().Be("AB");
        result.ServiceData.Should().ContainKey((ushort)0xFE95);
        result.ServiceData[0xFE95].Should().Equal(0x01, 0x02, 0x03);
        result.ManufacturerData.Should().ContainKey((ushort)0x0499);
        result.ManufacturerData[0x0499].Should().Equal(0x0A, 0x0B);
    }

    [Fact]
    public void Parse_ShortenedLocalName_IsAlsoRead()
    {
        var gap = new byte[] { 0x03, 0x08, 0x48, 0x69 };

        GapAdvertisementParser.Parse(gap).LocalName.Should().Be("Hi");
    }

    [Fact]
    public void Parse_EmptyInput_YieldsEmptyResult()
    {
        var result = GapAdvertisementParser.Parse(ReadOnlySpan<byte>.Empty);

        result.LocalName.Should().BeNull();
        result.ServiceData.Should().BeEmpty();
        result.ManufacturerData.Should().BeEmpty();
    }

    [Fact]
    public void Parse_TruncatedFinalAd_IsSafe_AndReturnsPrecedingStructures()
    {
        var gap = new byte[]
        {
            0x06, 0x16, 0x95, 0xFE, 0x01, 0x02, 0x03,
            0x05, 0xFF, 0x99
        };

        var result = GapAdvertisementParser.Parse(gap);

        result.ServiceData.Should().ContainKey((ushort)0xFE95);
        result.ManufacturerData.Should().BeEmpty("the truncated manufacturer structure must be dropped, not throw");
    }

    [Fact]
    public void Parse_ZeroLengthField_StopsWalkingSafely()
    {
        var gap = new byte[]
        {
            0x06, 0x16, 0x95, 0xFE, 0x01, 0x02, 0x03,
            0x00,
            0x05, 0xFF, 0x99, 0x04, 0x0A, 0x0B
        };

        var result = GapAdvertisementParser.Parse(gap);

        result.ServiceData.Should().ContainKey((ushort)0xFE95);
    }

    [Fact]
    public void Parse_ServiceData16_WithNoDataBytes_IsSafe()
    {
        var gap = new byte[] { 0x03, 0x16, 0x95, 0xFE };

        var result = GapAdvertisementParser.Parse(gap);

        result.ServiceData.Should().ContainKey((ushort)0xFE95);
        result.ServiceData[0xFE95].Should().BeEmpty();
    }
}
