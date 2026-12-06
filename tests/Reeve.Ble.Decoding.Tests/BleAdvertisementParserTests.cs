using AwesomeAssertions;
using NSubstitute;
using Xunit;

namespace Reeve.Ble.Decoding.Tests;

public class BleAdvertisementParserTests
{
    private static BluetoothAdvertisement Adv(string? name = "dev") => new(
        Address: "AA:BB:CC:DD:EE:FF",
        Name: name,
        Rssi: -50,
        ManufacturerData: new Dictionary<ushort, byte[]>(),
        ServiceData: new Dictionary<string, byte[]>(),
        Timestamp: DateTimeOffset.UtcNow);

    private sealed class StubDecoder(string name, bool canDecode, DeviceData result) : IBleDecoder
    {
        public string Name => name;
        public bool CanDecode(BluetoothAdvertisement advertisement) => canDecode;
        public DeviceData Decode(BluetoothAdvertisement advertisement) => result;
    }

    private sealed class ThrowingDecoder : IBleDecoder
    {
        public string Name => "Faulty";
        public bool CanDecode(BluetoothAdvertisement advertisement) => true;
        public DeviceData Decode(BluetoothAdvertisement advertisement) => throw new ArgumentOutOfRangeException(nameof(advertisement));
    }

    [Fact]
    public void Parse_ContainsADecoderFault_AndCountsItAgainstThatDecoder()
    {
        var metrics = Substitute.For<IBleDecodeMetrics>();
        var parser = new BleAdvertisementParser([new ThrowingDecoder()], metrics);

        var parse = () => parser.Parse(Adv());

        parse.Should().NotThrow("one malformed advertisement must not take down the host's receive path")
            .Which.Capabilities.Should().BeEmpty("a failed decode yielded nothing a host could keep as sensor state");
        metrics.Received(1).RecordAdvertisement("Faulty", "error");
        metrics.DidNotReceive().RecordAdvertisement(Arg.Any<string>(), "success");
    }

    [Fact]
    public void Parse_UsesFirstMatchingDecoder()
    {
        var first = new DeviceData("First", null, "f", new Dictionary<string, object>(), ["A"]);
        var second = new DeviceData("Second", null, "s", new Dictionary<string, object>(), ["B"]);
        var parser = new BleAdvertisementParser(
        [
            new StubDecoder("no", canDecode: false, first),
            new StubDecoder("yes-1", canDecode: true, first),
            new StubDecoder("yes-2", canDecode: true, second)
        ]);

        parser.Parse(Adv()).Vendor.Should().Be("First");
    }

    [Fact]
    public void Parse_FallsBackToGeneric_WhenNoDecoderMatches()
    {
        var parser = new BleAdvertisementParser([new StubDecoder("no", canDecode: false,
            new DeviceData("x", null, "x", new Dictionary<string, object>(), []))]);

        var result = parser.Parse(Adv(name: "friendly"));

        result.Vendor.Should().Be("Generic");
        result.FriendlyName.Should().Be("friendly");
        result.Capabilities.Should().BeEmpty();
    }

    [Fact]
    public void Parse_GenericFallback_UsesAddress_WhenNoName()
    {
        var parser = new BleAdvertisementParser(Array.Empty<IBleDecoder>());

        parser.Parse(Adv(name: null)).FriendlyName.Should().Be("AA:BB:CC:DD:EE:FF");
    }
}
