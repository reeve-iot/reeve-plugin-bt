using AwesomeAssertions;
using Xunit;

namespace Reeve.Ble.Decoding.Tests;

public class SwitchBotDecoderTests
{
    private const string ServiceUuid = "0000fd3d-0000-1000-8000-00805f9b34fb";
    private const string LegacyServiceUuid = "00000d00-0000-1000-8000-00805f9b34fb";
    private const ushort SwitchBotCompany = 0x0969;
    private readonly SwitchBotDecoder _decoder = new();

    private static BluetoothAdvertisement Adv(byte[]? serviceData, byte[]? manufacturerData = null, string uuid = ServiceUuid) => new(
        Address: "AA:BB:CC:DD:EE:FF",
        Name: null,
        Rssi: -50,
        ManufacturerData: manufacturerData is null ? [] : new Dictionary<ushort, byte[]> { [SwitchBotCompany] = manufacturerData },
        ServiceData: serviceData is null ? [] : new Dictionary<string, byte[]> { [uuid] = serviceData },
        Timestamp: DateTimeOffset.UtcNow);

    [Fact]
    public void Meter_ServiceData_ReadsTemperatureHumidityAndBattery()
    {
        var result = _decoder.Decode(Adv([0x54, 0x00, 0x64, 0x06, 0x98, 0x35]));

        result.Vendor.Should().Be("SwitchBot");
        result.ProductId.Should().Be("Meter");
        result.Telemetry["temperature"].Should().Be(24.6);
        result.Telemetry["humidity"].Should().Be(53.0);
        result.Telemetry["battery"].Should().Be(100);
        result.Capabilities.Should().BeEquivalentTo(["Temperature", "Humidity", "Battery"]);
    }

    [Fact]
    public void MeterPlus_BelowZero_ReadsANegativeTemperature()
    {
        var result = _decoder.Decode(Adv([0x69, 0x00, 0x5A, 0x03, 0x05, 0x28]));

        result.ProductId.Should().Be("Meter Plus");
        result.Telemetry["temperature"].Should().Be(-5.3);
        result.Telemetry["humidity"].Should().Be(40.0);
        result.Telemetry["battery"].Should().Be(90);
    }

    [Fact]
    public void Meter_FahrenheitDisplayFlag_DoesNotChangeTheCelsiusReading()
    {
        var result = _decoder.Decode(Adv([0x54, 0x00, 0x64, 0x06, 0x98, 0xB5]));

        result.Telemetry["temperature"].Should().Be(24.6);
        result.Telemetry["humidity"].Should().Be(53.0);
    }

    [Fact]
    public void Meter_ThatHasNotMeasuredYet_ReportsNothing()
    {
        var result = _decoder.Decode(Adv([0x54, 0x00, 0x64, 0x00, 0x00, 0x00]));

        result.Telemetry.Should().BeEmpty();
        result.Capabilities.Should().BeEmpty();
    }

    [Fact]
    public void Meter_ManufacturerDataReading_WinsOverTheServiceData()
    {
        var result = _decoder.Decode(Adv(
            [0x77, 0x00, 0x4B],
            [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x01, 0x00, 0x02, 0x8A, 0x3C, 0x00]));

        result.ProductId.Should().Be("Indoor/Outdoor Thermo-Hygrometer");
        result.Telemetry["temperature"].Should().Be(10.2);
        result.Telemetry["humidity"].Should().Be(60.0);
        result.Telemetry["battery"].Should().Be(75);
    }

    [Fact]
    public void MeterProCo2_ReadsCarbonDioxide()
    {
        var result = _decoder.Decode(Adv(
            [0x35, 0x00, 0x64],
            [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x01, 0x00, 0x05, 0x95, 0x2D, 0x00, 0x00, 0x03, 0x20, 0x00]));

        result.Telemetry["temperature"].Should().Be(21.5);
        result.Telemetry["co2"].Should().Be(800);
        result.Capabilities.Should().Contain("Co2");
    }

    [Fact]
    public void MeterProCo2_ValueAboveTheSensorRange_IsLeftOut()
    {
        var result = _decoder.Decode(Adv(
            [0x35, 0x00, 0x64],
            [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x01, 0x00, 0x05, 0x95, 0x2D, 0x00, 0x00, 0x27, 0x10, 0x00]));

        result.Telemetry.Should().ContainKey("temperature");
        result.Telemetry.Should().NotContainKey("co2");
    }

    [Fact]
    public void Hub2_ReadsClimateAndIlluminance()
    {
        var result = _decoder.Decode(Adv(
            [0x76, 0x00],
            [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x00, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x0C, 0x04, 0x97, 0x37, 0x00]));

        result.Telemetry["temperature"].Should().Be(23.4);
        result.Telemetry["humidity"].Should().Be(55.0);
        result.Telemetry["illuminance"].Should().Be(205);
        result.Telemetry.Should().NotContainKey("battery");
    }

    [Theory]
    [InlineData(0x00, false)]
    [InlineData(0x40, true)]
    public void MotionSensor_ServiceData_ReadsMotionAndBattery(byte status, bool motion)
    {
        var result = _decoder.Decode(Adv([0x73, status, 0x62, 0x00, 0x10, 0x01]));

        result.Telemetry["motion"].Should().Be(motion);
        result.Telemetry["battery"].Should().Be(98);
        result.Capabilities.Should().BeEquivalentTo(["Motion", "Battery"]);
    }

    [Theory]
    [InlineData(0x00, false)]
    [InlineData(0x02, true)]
    [InlineData(0x04, true)]
    public void ContactSensor_ServiceData_ReadsOpenAndLeftOpenAsOpen(byte sensorData, bool open)
    {
        var result = _decoder.Decode(Adv([0x64, 0x40, 0x5F, sensorData, 0x00, 0x10, 0x00, 0x20, 0x01]));

        result.Telemetry["contact"].Should().Be(open);
        result.Telemetry["motion"].Should().Be(true);
        result.Telemetry["battery"].Should().Be(95);
        result.Capabilities.Should().BeEquivalentTo(["Motion", "Contact", "Battery"]);
    }

    [Fact]
    public void LeakDetector_ReadsLeakTamperAndBattery()
    {
        var result = _decoder.Decode(Adv(
            [0x26, 0x00, 0x4E],
            [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x10, 0x89, 0x03]));

        result.Telemetry["leak"].Should().Be(true);
        result.Telemetry["tamper"].Should().Be(true);
        result.Telemetry["battery"].Should().Be(9);
        result.Telemetry["battery_low"].Should().Be(true);
    }

    [Fact]
    public void LegacyServiceUuid_IsDecodedLikeTheCurrentOne()
    {
        var result = _decoder.Decode(Adv([0x54, 0x00, 0x64, 0x06, 0x98, 0x35], uuid: LegacyServiceUuid));

        result.Telemetry["temperature"].Should().Be(24.6);
    }

    [Fact]
    public void EncryptionFlag_DoesNotChangeTheDeviceType()
    {
        _decoder.CanDecode(Adv([0xD4, 0x00, 0x64, 0x06, 0x98, 0x35])).Should().BeTrue();
    }

    [Theory]
    [InlineData((byte)'c')]
    [InlineData((byte)'H')]
    [InlineData((byte)'g')]
    [InlineData((byte)'o')]
    [InlineData((byte)'u')]
    public void DeviceThatNeedsAConnection_IsNotClaimed(byte deviceType)
    {
        _decoder.CanDecode(Adv([deviceType, 0x00, 0x64, 0x00, 0x00, 0x00])).Should().BeFalse();
    }

    [Fact]
    public void AdvertisementWithoutServiceData_IsNotClaimed()
    {
        _decoder.CanDecode(Adv(null, [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x01, 0x00, 0x02, 0x8A, 0x3C, 0x00])).Should().BeFalse();
    }

    [Fact]
    public void Decode_NeverThrows_OnTruncatedOrRandomData()
    {
        var random = new Random(20261227);
        byte[] deviceTypes = [0x54, 0x69, 0x77, 0x34, 0x35, 0x76, 0x73, 0x64, 0x26, 0x14, 0x15, 0x06];
        for (var i = 0; i < 20_000; i++)
        {
            var service = new byte[random.Next(0, 12)];
            random.NextBytes(service);
            if (service.Length > 0) service[0] = deviceTypes[i % deviceTypes.Length];
            var manufacturer = new byte[random.Next(0, 24)];
            random.NextBytes(manufacturer);
            var adv = Adv(service, manufacturer);

            var decode = () => _decoder.CanDecode(adv) ? _decoder.Decode(adv) : null;

            decode.Should().NotThrow($"service {Convert.ToHexString(service)} manufacturer {Convert.ToHexString(manufacturer)}");
        }
    }
}
