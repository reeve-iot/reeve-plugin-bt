using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.Core;
using Xunit;

namespace Reeve.Ble.Decoding.Tests;

public class MiBeaconDecoderTests
{
    private readonly IBindkeyStore _bindkeyStore;
    private readonly ILogger<MiBeaconDecoder> _logger;
    private readonly MiBeaconDecoder _decoder;

    public MiBeaconDecoderTests()
    {
        _bindkeyStore = Substitute.For<IBindkeyStore>();
        _logger = Substitute.For<ILogger<MiBeaconDecoder>>();
        _decoder = new MiBeaconDecoder(_bindkeyStore, _logger, NoopBleDecodeMetrics.Instance);
    }

    private static BluetoothAdvertisement Adv(byte[] fe95, string address = "AA:BB:CC:DD:EE:FF") => new(
        address,
        null,
        -60,
        new Dictionary<ushort, byte[]>(),
        new Dictionary<string, byte[]> { { "0000fe95-0000-1000-8000-00805f9b34fb", fe95 } },
        DateTimeOffset.UtcNow
    );

    [Fact]
    public void CanDecode_ShouldReturnTrue_WhenMiServiceUuidPresent()
    {
        _decoder.CanDecode(Adv(new byte[] { 0x00, 0x00, 0x5B, 0x05, 0x01 })).Should().BeTrue();
    }

    [Fact]
    public void Decode_LYWSD03MMC_ShouldReturnTemperature()
    {
        var result = _decoder.Decode(Adv(
            new byte[] { 0x40, 0x20, 0x5B, 0x05, 0x01, 0x04, 0x10, 0x02, 0xFA, 0x00 }));

        result.Vendor.Should().Be("Xiaomi");
        result.ProductId.Should().Be("055B");
        result.FriendlyName.Should().Be("LYWSD03MMC");
        result.Telemetry.Should().ContainKey("temperature");
        result.Telemetry["temperature"].Should().Be(25.0);
        result.Capabilities.Should().Contain("Temperature");
    }

    [Fact]
    public void Decode_LYWSD03MMC_Encrypted_ShouldReturnHumidity()
    {
        const string address = "A4:C1:38:02:83:F4";
        _bindkeyStore.GetBindkey(address)
            .Returns(Convert.FromHexString("e9ea895fac7cca6d30532432a516f3a8"));

        var fe95 = new byte[]
        {
            0x58, 0x58, 0x5B, 0x05, 0x50, 0xF4, 0x83, 0x02, 0x38, 0xC1, 0xA4,
            0x95, 0xEF, 0x58, 0x76, 0x3C, 0x26, 0x00, 0x00, 0x97, 0xE2, 0xAB, 0xB5
        };

        var result = _decoder.Decode(Adv(fe95, address));

        result.Vendor.Should().Be("Xiaomi");
        result.ProductId.Should().Be("055B");
        result.FriendlyName.Should().Be("LYWSD03MMC");
        result.Telemetry.Should().ContainKey("humidity");
        result.Telemetry["humidity"].Should().Be(46.7);
        result.Capabilities.Should().Contain("Humidity");
    }

    [Fact]
    public void Decode_HHCCJCY01_ShouldReturnIlluminanceMoistureAndConductivity()
    {
        var result = _decoder.Decode(Adv(new byte[]
        {
            0x40, 0x00, 0x98, 0x00, 0x01,
            0x07, 0x10, 0x03, 0xE8, 0x03, 0x00,
            0x08, 0x10, 0x01, 0x32,
            0x09, 0x10, 0x02, 0xC8, 0x00
        }));

        result.Vendor.Should().Be("Xiaomi");
        result.ProductId.Should().Be("0098");
        result.FriendlyName.Should().Be("HHCCJCY01");
        result.Telemetry["illuminance"].Should().Be(1000u);
        result.Telemetry["moisture"].Should().Be(50);
        result.Telemetry["conductivity"].Should().Be((ushort)200);
        result.Capabilities.Should().Contain("Illuminance");
        result.Capabilities.Should().Contain("Moisture");
        result.Capabilities.Should().Contain("Conductivity");
    }

    [Fact]
    public void Decode_LYWSDCGQ_ShouldReturnTemperatureAndHumidity()
    {
        var result = _decoder.Decode(Adv(new byte[]
        {
            0x60, 0x00, 0xAA, 0x01, 0x02,
            0x00,
            0x0D, 0x10, 0x04, 0xE1, 0x00, 0x58, 0x02
        }));

        result.Vendor.Should().Be("Xiaomi");
        result.ProductId.Should().Be("01AA");
        result.FriendlyName.Should().Be("LYWSDCGQ");
        result.Telemetry["temperature"].Should().Be(22.5);
        result.Telemetry["humidity"].Should().Be(60.0);
        result.Capabilities.Should().Contain("Temperature");
        result.Capabilities.Should().Contain("Humidity");
    }

    [Fact]
    public void Decode_JTYJGD03MI_ShouldReturnSmokeAlarm()
    {
        var result = _decoder.Decode(Adv(new byte[]
        {
            0x40, 0x00, 0x97, 0x09, 0x01,
            0x15, 0x10, 0x01, 0x01
        }));

        result.Vendor.Should().Be("Xiaomi");
        result.ProductId.Should().Be("0997");
        result.FriendlyName.Should().Be("JTYJGD03MI");
        result.Telemetry["smoke"].Should().Be(true);
        result.Capabilities.Should().Contain("Smoke");
    }

    private const string EncryptedAddress = "A4:C1:38:02:83:F4";

    private static readonly byte[] EncryptedFrame =
    [
        0x58, 0x58, 0x5B, 0x05, 0x50, 0xF4, 0x83, 0x02, 0x38, 0xC1, 0xA4,
        0x95, 0xEF, 0x58, 0x76, 0x3C, 0x26, 0x00, 0x00, 0x97, 0xE2, 0xAB, 0xB5
    ];

    private static (MiBeaconDecoder Decoder, IBleDecodeMetrics Metrics, ILogger<MiBeaconDecoder> Logger) DecoderWith(
        byte[]? bindkey)
    {
        var store = Substitute.For<IBindkeyStore>();
        store.GetBindkey(Arg.Any<string>()).Returns(bindkey);
        var metrics = Substitute.For<IBleDecodeMetrics>();
        var logger = Substitute.For<ILogger<MiBeaconDecoder>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        return (new MiBeaconDecoder(store, logger, metrics), metrics, logger);
    }

    private static List<(string Message, bool HasException)> LoggedEntries(ILogger<MiBeaconDecoder> logger) =>
        logger.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(c => (c.GetArguments()[2]!.ToString()!, c.GetArguments()[3] is Exception))
            .ToList();

    [Fact]
    public void Decode_EncryptedFrameWithoutABindkey_ReturnsNoReadingsAndCountsTheFailure()
    {
        var (decoder, metrics, logger) = DecoderWith(null);

        var result = decoder.Decode(Adv(EncryptedFrame, EncryptedAddress));

        result.ProductId.Should().Be("055B");
        result.FriendlyName.Should().Be("LYWSD03MMC");
        result.Telemetry.Should().BeEmpty();
        result.Capabilities.Should().BeEmpty();
        metrics.Received(1).RecordDecryptionFailure("Xiaomi");
        LoggedEntries(logger).Should().Equal(("Encrypted MiBeacon received but no bindkey found for device", false));
    }

    [Fact]
    public void Decode_EncryptedFrameWithAWrongBindkey_ReturnsNoReadingsAndCountsTheFailure()
    {
        var (decoder, metrics, logger) = DecoderWith(new byte[16]);

        var result = decoder.Decode(Adv(EncryptedFrame, EncryptedAddress));

        result.ProductId.Should().Be("055B");
        result.Telemetry.Should().BeEmpty();
        result.Capabilities.Should().BeEmpty();
        metrics.Received(1).RecordDecryptionFailure("Xiaomi");
        LoggedEntries(logger).Should().Equal(("Failed to decrypt MiBeacon frame", true));
    }

    [Fact]
    public void Decode_EncryptedPayloadShorterThanTheTrailer_ReturnsNoReadingsAndCountsTheFailure()
    {
        var (decoder, metrics, _) = DecoderWith(new byte[16]);

        var result = decoder.Decode(Adv([0x48, 0x00, 0x5B, 0x05, 0x01, 0xAA, 0xBB]));

        result.Telemetry.Should().BeEmpty();
        metrics.Received(1).RecordDecryptionFailure("Xiaomi");
    }

    [Fact]
    public void Decode_EncryptedFrameWithTheRightBindkey_CountsNoFailure()
    {
        var (decoder, metrics, _) = DecoderWith(Convert.FromHexString("e9ea895fac7cca6d30532432a516f3a8"));

        var result = decoder.Decode(Adv(EncryptedFrame, EncryptedAddress));

        result.Telemetry["humidity"].Should().Be(46.7);
        metrics.DidNotReceiveWithAnyArgs().RecordDecryptionFailure(default!);
    }

    [Fact]
    public void Decode_UnencryptedFrame_DoesNotAskForABindkey()
    {
        _decoder.Decode(Adv([0x40, 0x20, 0x5B, 0x05, 0x01, 0x04, 0x10, 0x02, 0xFA, 0x00]));

        _bindkeyStore.DidNotReceiveWithAnyArgs().GetBindkey(default!);
    }

    [Fact]
    public void Decode_FrameWithMacAndCapabilityBytes_SkipsThemToReachTheObjects()
    {
        var result = _decoder.Decode(Adv(
        [
            0x70, 0x00, 0x5B, 0x05, 0x01,
            0xF4, 0x83, 0x02, 0x38, 0xC1, 0xA4,
            0x08,
            0x04, 0x10, 0x02, 0xFA, 0x00
        ]));

        result.Telemetry["temperature"].Should().Be(25.0);
        result.Capabilities.Should().Equal("Temperature");
    }

    [Theory]
    [InlineData(new byte[] { 0x00, 0x00, 0x5B, 0x05, 0x01, 0x04, 0x10, 0x02, 0xFA, 0x00 })]
    [InlineData(new byte[] { 0x40, 0x00, 0x5B, 0x05, 0x01 })]
    [InlineData(new byte[] { 0x70, 0x00, 0x5B, 0x05, 0x01, 0xF4, 0x83, 0x02, 0x38, 0xC1, 0xA4, 0x08 })]
    public void Decode_FrameWithoutObjectBytes_ReturnsTheProductWithoutReadings(byte[] frame)
    {
        var result = _decoder.Decode(Adv(frame));

        result.ProductId.Should().Be("055B");
        result.FriendlyName.Should().Be("LYWSD03MMC");
        result.Telemetry.Should().BeEmpty();
        result.Capabilities.Should().BeEmpty();
    }

    [Fact]
    public void Decode_FrameShorterThanTheHeader_ReturnsTheGenericDeviceWithoutAProduct()
    {
        var result = _decoder.Decode(Adv([0x40, 0x20, 0x5B, 0x05]));

        result.Vendor.Should().Be("Xiaomi");
        result.ProductId.Should().BeNull();
        result.FriendlyName.Should().Be("Mi Device");
        result.Telemetry.Should().BeEmpty();
    }

    [Fact]
    public void Decode_UnknownProduct_IsNamedAfterItsId()
    {
        var result = _decoder.Decode(Adv([0x00, 0x00, 0xCD, 0xAB, 0x01]));

        result.ProductId.Should().Be("ABCD");
        result.FriendlyName.Should().Be("Mi ABCD");
    }
}
