using AwesomeAssertions;
using Xunit;

namespace Reeve.Ble.Decoding.Tests;

public class BTHomeDecoderTests
{
    private const string BTHomeUuid = "0000fcd2-0000-1000-8000-00805f9b34fb";
    private readonly BTHomeDecoder _decoder = new();

    private static BluetoothAdvertisement Adv(byte[] serviceData) => new(
        Address: "AA:BB:CC:DD:EE:FF",
        Name: "bthome",
        Rssi: -50,
        ManufacturerData: new Dictionary<ushort, byte[]>(),
        ServiceData: new Dictionary<string, byte[]> { [BTHomeUuid] = serviceData },
        Timestamp: DateTimeOffset.UtcNow);

    [Fact]
    public void CanDecode_TrueWhenBTHomeServiceDataPresent()
    {
        _decoder.CanDecode(Adv([0x40])).Should().BeTrue();
    }

    [Fact]
    public void Decode_V2Unencrypted_ReadsBatteryTemperatureHumidity()
    {
        var result = _decoder.Decode(Adv(
        [
            0x40,
            0x01, 0x61,
            0x02, 0xC4, 0x09,
            0x03, 0x8E, 0x16
        ]));

        result.Telemetry["battery"].Should().Be(97);
        result.Telemetry["temperature"].Should().Be(25.0);
        ((double)result.Telemetry["humidity"]).Should().BeApproximately(57.74, 1e-9);
        result.Capabilities.Should().Contain(["Battery", "Temperature", "Humidity"]);
    }

    [Fact]
    public void Decode_AtcFirmwareFrameLeadingWithPacketId_ReadsEveryReading()
    {
        var result = _decoder.Decode(Adv([0x40, 0x00, 0x09, 0x01, 0x5D, 0x02, 0x5D, 0x09, 0x03, 0xB7, 0x18]));

        result.Telemetry["battery"].Should().Be(93);
        ((double)result.Telemetry["temperature"]).Should().BeApproximately(23.97, 1e-9);
        ((double)result.Telemetry["humidity"]).Should().BeApproximately(63.27, 1e-9);
        result.Capabilities.Should().BeEquivalentTo(["Battery", "Temperature", "Humidity"]);
    }

    [Fact]
    public void Decode_ShellyBluHtFrame_ReadsReadingsAfterObjectsItDoesNotSurface()
    {
        var result = _decoder.Decode(Adv([0x40, 0x00, 0x2E, 0x01, 0x64, 0x1E, 0x01, 0x2E, 0x34, 0x45, 0x16, 0x01]));

        result.Telemetry["battery"].Should().Be(100);
        ((double)result.Telemetry["humidity"]).Should().Be(52);
        ((double)result.Telemetry["temperature"]).Should().BeApproximately(27.8, 1e-9);
        result.Capabilities.Should().BeEquivalentTo(["Battery", "Temperature", "Humidity"]);
    }

    [Fact]
    public void Decode_TriggerBasedFrameWithVariableLengthObjects_SkipsThemByTheirLengthByte()
    {
        var result = _decoder.Decode(Adv(
        [
            0x44,
            0x00, 0x07,
            0x01, 0x50,
            0x3B, 0x01, 0x03, 0x05,
            0x45, 0x11, 0x01,
            0x53, 0x02, 0x68, 0x69,
            0xF0, 0x01, 0x00,
        ]));

        result.Telemetry["battery"].Should().Be(80);
        ((double)result.Telemetry["temperature"]).Should().BeApproximately(27.3, 1e-9);
    }

    [Theory]
    [InlineData(new byte[] { 0x40, 0x57, 0xEA }, -22.0)]
    [InlineData(new byte[] { 0x40, 0x58, 0xEA }, -7.7)]
    [InlineData(new byte[] { 0x40, 0x45, 0x11, 0x01 }, 27.3)]
    [InlineData(new byte[] { 0x40, 0x45, 0xF6, 0xFF }, -1.0)]
    [InlineData(new byte[] { 0x40, 0x02, 0x9C, 0xFF }, -1.0)]
    public void Decode_AlternateTemperatureEncodings_ReadInCelsius(byte[] frame, double expected)
    {
        var result = _decoder.Decode(Adv(frame));

        ((double)result.Telemetry["temperature"]).Should().BeApproximately(expected, 1e-9);
        result.Capabilities.Should().Equal("Temperature");
    }

    [Theory]
    [InlineData(new byte[] { 0x40, 0x3B, 0xE1, 0x03, 0x05, 0x45, 0x11, 0x01 })]
    [InlineData(new byte[] { 0x40, 0x53, 0x00, 0x45, 0x11, 0x01 })]
    public void Decode_VariableLengthObjectEdgeCases_StillFrameTheNextReading(byte[] frame)
    {
        var result = _decoder.Decode(Adv(frame));

        ((double)result.Telemetry["temperature"]).Should().BeApproximately(27.3, 1e-9);
    }

    [Fact]
    public void Decode_ObjectIdOutsideTheSpec_KeepsReadingsBeforeItAndStops()
    {
        var result = _decoder.Decode(Adv([0x40, 0x00, 0x01, 0x01, 0x61, 0xFE, 0x03, 0xBF, 0x13]));

        result.Telemetry.Should().ContainKey("battery").WhoseValue.Should().Be(97);
        result.Telemetry.Should().NotContainKey("humidity");
    }

    [Theory]
    [InlineData(new byte[] { 0x40, 0x01, 0x5D, 0x02, 0x5D })]
    [InlineData(new byte[] { 0x40, 0x01, 0x5D, 0x53, 0x08, 0x41 })]
    [InlineData(new byte[] { 0x40, 0x01, 0x5D, 0x53 })]
    [InlineData(new byte[] { 0x40, 0x01, 0x5D, 0x3B, 0x02, 0x03 })]
    public void Decode_TruncatedFrame_KeepsCompleteObjectsWithoutThrowing(byte[] frame)
    {
        var result = _decoder.Decode(Adv(frame));

        result.Telemetry.Should().BeEquivalentTo(new Dictionary<string, object> { ["battery"] = 93 });
    }

    [Fact]
    public void Decode_EncryptedBit_NoOpsToGeneric()
    {
        var result = _decoder.Decode(Adv([0x41, 0x01, 0x61]));

        result.Telemetry.Should().BeEmpty();
        result.Capabilities.Should().BeEmpty();
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0x20, 0x01, 0x61 })]
    [InlineData(new byte[] { 0x60, 0x01, 0x61 })]
    public void Decode_EmptyFrameOrVersionOtherThanTwo_ReturnsTheGenericDeviceWithoutAProduct(byte[] frame)
    {
        var result = _decoder.Decode(Adv(frame));

        result.Vendor.Should().Be("BTHome");
        result.ProductId.Should().BeNull();
        result.FriendlyName.Should().Be("bthome");
        result.Telemetry.Should().BeEmpty();
        result.Capabilities.Should().BeEmpty();
    }

    [Fact]
    public void Decode_V2Frame_NamesTheProductV2()
    {
        var result = _decoder.Decode(Adv([0x40, 0x01, 0x61]));

        result.Vendor.Should().Be("BTHome");
        result.ProductId.Should().Be("v2");
        result.FriendlyName.Should().Be("bthome");
    }

    [Theory]
    [InlineData(new byte[] { 0x40, 0x01, 0x5D, 0x3B })]
    [InlineData(new byte[] { 0x40, 0x01, 0x5D, 0x54 })]
    public void Decode_VariableLengthObjectWithoutItsLengthByte_KeepsCompleteObjects(byte[] frame)
    {
        var result = _decoder.Decode(Adv(frame));

        result.Telemetry.Should().BeEquivalentTo(new Dictionary<string, object> { ["battery"] = 93 });
    }

    [Fact]
    public void Decode_RawObject_IsSkippedByItsLengthByte()
    {
        var result = _decoder.Decode(Adv([0x40, 0x54, 0x02, 0xAA, 0xBB, 0x45, 0x11, 0x01]));

        ((double)result.Telemetry["temperature"]).Should().BeApproximately(27.3, 1e-9);
    }

    [Fact]
    public void Decode_RepeatedReading_KeepsTheLastValueAndListsTheCapabilityOnce()
    {
        var result = _decoder.Decode(Adv([0x40, 0x02, 0xC4, 0x09, 0x45, 0x11, 0x01]));

        ((double)result.Telemetry["temperature"]).Should().BeApproximately(27.3, 1e-9);
        result.Capabilities.Should().Equal("Temperature");
    }
}
