using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace Reeve.Ble.Decoding.Tests;

public class IbeaconDecoderTests
{
    private const ushort Apple = 0x004C;
    private readonly IbeaconDecoder _decoder = new();

    private static readonly byte[] Frame =
    [
        0x02, 0x15,
        0xE2, 0xC5, 0x6D, 0xB5, 0xDF, 0xFB, 0x48, 0xD2, 0xB0, 0x60, 0xD0, 0xF5, 0xA7, 0x10, 0x96, 0xE0,
        0x01, 0x02,
        0xFF, 0xFE,
        0xC5
    ];

    private static BluetoothAdvertisement Adv(byte[] frame, short rssi = -59, string? name = "Tag", ushort company = Apple) => new(
        "C0:11:22:33:44:55", name, rssi, new Dictionary<ushort, byte[]> { [company] = frame },
        new Dictionary<string, byte[]>(), DateTimeOffset.UnixEpoch);

    [Fact]
    public void Decode_ReadsIdentityAndMeasuredPower()
    {
        var result = _decoder.Decode(Adv(Frame));

        result.Vendor.Should().Be("iBeacon");
        result.FriendlyName.Should().Be("Tag");
        result.Capabilities.Should().Equal("IBeacon");
        result.Telemetry["presence"].Should().Be(true);
        result.Telemetry["ibeacon_uuid"].Should().Be("e2c56db5-dffb-48d2-b060-d0f5a71096e0");
        result.Telemetry["ibeacon_major"].Should().Be(258);
        result.Telemetry["ibeacon_minor"].Should().Be(65534);
        result.Telemetry["measured_power"].Should().Be(-59);
    }

    [Theory]
    [InlineData(-59, 1)]
    [InlineData(-40, 0)]
    [InlineData(-75, 6)]
    [InlineData(-100, 53)]
    public void Decode_EstimatesTheDistanceFromTheSignalStrength(short rssi, int metres)
    {
        _decoder.Decode(Adv(Frame, rssi)).Telemetry["distance"].Should().Be(metres);
    }

    [Fact]
    public void Decode_CapsTheDistanceEstimate()
    {
        var weak = Frame.ToArray();
        weak[22] = 0xFD;

        _decoder.Decode(Adv(weak, -63)).Telemetry["distance"].Should().Be(400);
    }

    [Theory]
    [InlineData(0x00, -60)]
    [InlineData(0xC5, 0)]
    public void Decode_WithoutAMeasuredPowerOrSignalStrength_GivesNoDistance(byte power, short rssi)
    {
        var frame = Frame.ToArray();
        frame[22] = power;

        var result = _decoder.Decode(Adv(frame, rssi));

        result.Telemetry.Should().NotContainKey("distance");
        result.Telemetry["presence"].Should().Be(true);
    }

    [Fact]
    public void Decode_UnnamedBeacon_IsNamedAfterMajorAndMinor()
    {
        _decoder.Decode(Adv(Frame, name: null)).FriendlyName.Should().Be("iBeacon 258/65534");
    }

    [Fact]
    public void CanDecode_OnlyAppleProximityFramesOfFullLength()
    {
        _decoder.CanDecode(Adv(Frame)).Should().BeTrue();
        _decoder.CanDecode(Adv(Frame, company: 0x0059)).Should().BeFalse();
        _decoder.CanDecode(Adv(Frame[..22])).Should().BeFalse();
        _decoder.CanDecode(Adv([0x10, 0x05, 0x01, 0x18, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]))
            .Should().BeFalse("an Apple continuity frame is not an iBeacon");
    }

    [Fact]
    public void CanDecode_FalseForAHydrometerThatSendsMeasurementsAsMajorAndMinor()
    {
        var tilt = Frame.ToArray();
        Convert.FromHexString("A495BB70C5B14B44B5121370F02D74DE").CopyTo(tilt, 2);

        _decoder.CanDecode(Adv(tilt)).Should().BeFalse();
    }

    [Fact]
    public void Decode_NeverThrows_OnTruncatedOrRandomData()
    {
        var random = new Random(20261227);
        for (var i = 0; i < 20_000; i++)
        {
            var frame = new byte[random.Next(0, 32)];
            random.NextBytes(frame);
            if (frame.Length > 1 && i % 2 == 0) { frame[0] = 0x02; frame[1] = 0x15; }
            var adv = Adv(frame, (short)random.Next(-110, 10));

            var decode = () => _decoder.CanDecode(adv) ? _decoder.Decode(adv) : null;

            decode.Should().NotThrow(Convert.ToHexString(frame));
        }
    }

    public static TheoryData<int> RecordedFrames => new(Enumerable.Range(0, Recorded.Value.Length));

    private static readonly Lazy<JsonElement[]> Recorded = new(() =>
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Recorded", "ibeacon.json")));
        return document.RootElement.EnumerateArray().Select(e => e.Clone()).ToArray();
    });

    [Theory]
    [MemberData(nameof(RecordedFrames))]
    public void RecordedFrame_DecodesToWhatHomeAssistantsParserReturns(int index)
    {
        var frame = Recorded.Value[index];
        var advertisement = new BluetoothAdvertisement(
            "C0:11:22:33:44:55",
            frame.GetProperty("name").GetString(),
            frame.GetProperty("rssi").GetInt16(),
            frame.GetProperty("manufacturerData").EnumerateObject()
                .ToDictionary(p => ushort.Parse(p.Name), p => Convert.FromHexString(p.Value.GetString()!)),
            new Dictionary<string, byte[]>(),
            DateTimeOffset.UnixEpoch);

        var decoded = new BleAdvertisementParser([new IbeaconDecoder()]).Parse(advertisement);

        var beacon = frame.GetProperty("beacon");
        if (beacon.ValueKind == JsonValueKind.Null)
        {
            decoded.Telemetry.Should().BeEmpty(frame.GetRawText());
            decoded.Capabilities.Should().BeEmpty();
            return;
        }

        decoded.Telemetry["ibeacon_uuid"].Should().Be(beacon.GetProperty("uuid").GetString());
        decoded.Telemetry["ibeacon_major"].Should().Be(beacon.GetProperty("major").GetInt32());
        decoded.Telemetry["ibeacon_minor"].Should().Be(beacon.GetProperty("minor").GetInt32());
        decoded.Telemetry["measured_power"].Should().Be(beacon.GetProperty("power").GetInt32());
        if (beacon.GetProperty("distance").ValueKind == JsonValueKind.Null)
        {
            decoded.Telemetry.Should().NotContainKey("distance");
        }
        else
        {
            decoded.Telemetry["distance"].Should().Be(beacon.GetProperty("distance").GetInt32());
        }
    }
}
