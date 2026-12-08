using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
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
}
