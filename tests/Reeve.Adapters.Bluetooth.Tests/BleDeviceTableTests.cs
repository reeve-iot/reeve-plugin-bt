using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Adapters.Protocol;
using Reeve.Ble.Decoding;
using Xunit;

namespace Reeve.Adapters.Bluetooth.Tests;

public class BleDeviceTableTests
{
    private const string MiService = "0000fe95-0000-1000-8000-00805f9b34fb";
    private const string Sensor = "A4:C1:38:00:00:01";

    private readonly InMemoryBindkeyStore _bindkeys = new();
    private readonly ManualTimeProvider _time = new();
    private readonly BleAdvertisementParser _parser;

    public BleDeviceTableTests()
    {
        _parser = new BleAdvertisementParser(
            [new MiBeaconDecoder(_bindkeys, NullLogger<MiBeaconDecoder>.Instance), new IBeaconDecoder()]);
    }

    private BleDeviceTable.Heard? Hear(BleDeviceTable table, BluetoothAdvertisement adv, bool stableAddress = true)
    {
        var data = _parser.Parse(adv)!;
        return table.Hear(adv.Address, data, BleDeviceTable.Admits(new BleSighting(adv, stableAddress), data));
    }

    [Fact]
    public void RotatingPhoneAddresses_LeaveNoState()
    {
        var table = new BleDeviceTable(_time);

        for (var i = 0; i < 1000; i++)
        {
            Hear(table, Phone(RotatingAddress(i))).Should().BeNull();
            Hear(table, MiBeacon(RotatingAddress(i), [0x30, 0x58, 0x5B, 0x05, 0x01])).Should().BeNull();
        }

        table.Count.Should().Be(0);
        var snapshot = table.Snapshot();
        snapshot.Devices.Should().BeEmpty();
        snapshot.States.Should().BeEmpty();
    }

    [Fact]
    public void DecodedSensor_IsAdmitted_AndAnnouncedOnce()
    {
        var table = new BleDeviceTable(_time);

        var first = Hear(table, Temperature(Sensor, counter: 1));
        var second = Hear(table, Temperature(Sensor, counter: 2));

        first!.Value.Announce.Should().BeTrue();
        second!.Value.Announce.Should().BeFalse();
        second.Value.SequenceNumber.Should().Be(2);
        table.Count.Should().Be(1);
    }

    [Fact]
    public void EncryptedMiBeaconWithoutBindkey_IsAdmitted_SoThePluginCanOfferItForAKey()
    {
        var table = new BleDeviceTable(_time);

        var heard = Hear(table, EncryptedMiBeacon(Sensor));

        heard.Should().NotBeNull();
        heard!.Value.Merged.Capabilities.Should().BeEmpty();
        table.Count.Should().Be(1);
    }

    [Fact]
    public void EncryptedMiBeaconWithAWrongBindkey_IsStillAdmitted_SoTheKeyCanBeReplaced()
    {
        _bindkeys.SetBindkey(Sensor, new byte[16]);
        var table = new BleDeviceTable(_time);

        Hear(table, EncryptedMiBeacon(Sensor)).Should().NotBeNull();
    }

    [Fact]
    public void AdmittedDevice_KeepsMergingFramesThatDecodeNothing()
    {
        var table = new BleDeviceTable(_time);
        Hear(table, Temperature(Sensor, counter: 1));

        var heard = Hear(table, MiBeacon(Sensor, [0x30, 0x58, 0x5B, 0x05, 0x02]));

        heard.Should().NotBeNull();
        heard!.Value.Merged.Telemetry.Should().ContainKey("temperature");
    }

    [Fact]
    public void DeviceSilentPastTheHorizon_IsForgotten_AndAnnouncedAfreshWhenHeardAgain()
    {
        var table = new BleDeviceTable(_time, forgetAfter: TimeSpan.FromHours(24));
        Hear(table, Temperature(Sensor, counter: 1));
        table.Remember(Sensor, Discovery(Sensor));

        _time.Advance(TimeSpan.FromHours(25));
        table.Sweep(TimeSpan.FromMinutes(10), OfflineState);

        table.Count.Should().Be(0);
        table.Snapshot().Devices.Should().BeEmpty();
        Hear(table, Temperature(Sensor, counter: 2))!.Value.Announce.Should().BeTrue();
    }

    [Fact]
    public void DeviceSilentPastTheOfflineTimeout_GoesOfflineOnce_AndIsReannouncedOnReturn()
    {
        var table = new BleDeviceTable(_time);
        Hear(table, Temperature(Sensor, counter: 1));

        _time.Advance(TimeSpan.FromMinutes(11));
        var first = table.Sweep(TimeSpan.FromMinutes(10), OfflineState);
        var second = table.Sweep(TimeSpan.FromMinutes(10), OfflineState);

        first.Should().ContainSingle().Which.ExternalId.Should().Be(Sensor);
        second.Should().BeEmpty();
        table.Snapshot().States.Should().ContainSingle().Which.Telemetry.Should().ContainKey("online");
        Hear(table, Temperature(Sensor, counter: 2))!.Value.Announce.Should().BeTrue();
    }

    [Fact]
    public void FullTable_MakesRoomByDroppingTheLeastRecentlyHeard()
    {
        var table = new BleDeviceTable(_time, capacity: 2);
        Hear(table, Temperature("A4:C1:38:00:00:01", counter: 1));
        _time.Advance(TimeSpan.FromSeconds(1));
        Hear(table, Temperature("A4:C1:38:00:00:02", counter: 1));
        _time.Advance(TimeSpan.FromSeconds(1));
        Hear(table, Temperature("A4:C1:38:00:00:01", counter: 2));
        _time.Advance(TimeSpan.FromSeconds(1));

        Hear(table, Temperature("A4:C1:38:00:00:03", counter: 1));

        table.Count.Should().Be(2);
        Hear(table, Temperature("A4:C1:38:00:00:01", counter: 3))!.Value.Announce.Should().BeFalse();
        Hear(table, Temperature("A4:C1:38:00:00:02", counter: 2))!.Value.Announce
            .Should().BeTrue("the least recently heard device was the one pushed out");
    }

    [Fact]
    public void ForgottenReadings_AreNotRepublished_AndLeaveTheSnapshot()
    {
        var table = new BleDeviceTable(_time);
        Hear(table, Temperature(Sensor, counter: 1));
        table.Record(Sensor, new DeviceStateMessage(Sensor, new Dictionary<string, object> { ["temperature"] = 21.5 }));

        table.ForgetReadings(Sensor);
        var heard = Hear(table, MiBeacon(Sensor, [0x30, 0x58, 0x5B, 0x05, 0x02]));

        heard.Should().NotBeNull("the device stays tracked so a new bindkey can be offered for it");
        heard!.Value.Merged.Telemetry.Should().NotContainKey("temperature",
            "a reading decrypted with a removed bindkey must not be re-asserted as fresh");
        table.Snapshot().States.Should().BeEmpty();
    }

    [Fact]
    public void StateRecordedAfterTheDeviceWasForgotten_DoesNotBringItBack()
    {
        var table = new BleDeviceTable(_time, forgetAfter: TimeSpan.FromHours(1));
        Hear(table, Temperature(Sensor, counter: 1));
        _time.Advance(TimeSpan.FromHours(2));
        table.Sweep(TimeSpan.FromMinutes(10), OfflineState);

        table.Record(Sensor, OfflineState(Sensor));
        table.Remember(Sensor, Discovery(Sensor));

        table.Snapshot().Devices.Should().BeEmpty();
        table.Snapshot().States.Should().BeEmpty();
    }

    private static DeviceStateMessage OfflineState(string address) =>
        new(address, new Dictionary<string, object> { ["online"] = false }, Timestamp: DateTimeOffset.UtcNow);

    private static DiscoveredDeviceMessage Discovery(string address) =>
        new(address, "Xiaomi", ProductId: null, Model: null, FriendlyName: null, Capabilities: ["Temperature"], Metadata: null);

    private static string RotatingAddress(int i) => $"5A:{i >> 8 & 0xFF:X2}:{i & 0xFF:X2}:00:00:00";

    private static BluetoothAdvertisement Phone(string address) => new(
        address, null, -60,
        new Dictionary<ushort, byte[]> { [0x004C] = [0x10, 0x05, 0x01, 0x18, 0x00, 0x00, 0x00] },
        new Dictionary<string, byte[]>(),
        DateTimeOffset.UtcNow);

    private static BluetoothAdvertisement MiBeacon(string address, byte[] serviceData) => new(
        address, null, -60,
        new Dictionary<ushort, byte[]>(),
        new Dictionary<string, byte[]> { [MiService] = serviceData },
        DateTimeOffset.UtcNow);

    [Fact]
    public void UnchangedReadings_ArePublishedAgainOnlyAfterTheRepublishInterval()
    {
        var table = new BleDeviceTable(_time, unchangedRepublishAfter: TimeSpan.FromSeconds(60));

        var first = Hear(table, Temperature(Sensor, counter: 1));
        var repeats = Enumerable.Range(2, 20).Select(i => Hear(table, Temperature(Sensor, counter: (byte)i))!.Value).ToList();
        _time.Advance(TimeSpan.FromSeconds(60));
        var afterInterval = Hear(table, Temperature(Sensor, counter: 30));

        first!.Value.Publish.Should().BeTrue();
        repeats.Should().NotBeEmpty().And.OnlyContain(h => !h.Publish, "an advertisement that changes no reading is not a new state");
        afterInterval!.Value.Publish.Should().BeTrue("an unchanged reading is still re-asserted periodically so the device stays fresh");
    }

    [Fact]
    public void ChangedReading_IsPublishedAtOnce()
    {
        var table = new BleDeviceTable(_time, unchangedRepublishAfter: TimeSpan.FromSeconds(60));

        Hear(table, Temperature(Sensor, counter: 1));
        var changed = Hear(table, MiBeacon(Sensor, [0x40, 0x20, 0x5B, 0x05, 0x02, 0x04, 0x10, 0x02, 0xFB, 0x00]));

        changed!.Value.Publish.Should().BeTrue();
    }

    [Fact]
    public void Beacon_OnAStableAddress_IsAdmitted()
    {
        var table = new BleDeviceTable(_time);

        var heard = Hear(table, Beacon(Tag, rssi: -59));

        heard!.Value.Announce.Should().BeTrue();
        heard.Value.Merged.Telemetry["ibeacon_major"].Should().Be(1);
    }

    [Fact]
    public void Beacon_OnARotatingAddress_LeavesNoState()
    {
        var table = new BleDeviceTable(_time);

        for (var i = 0; i < 100; i++)
        {
            Hear(table, Beacon(RotatingAddress(i), rssi: -59), stableAddress: false).Should().BeNull();
        }

        table.Count.Should().Be(0);
    }

    [Fact]
    public void Sensor_OnARotatingAddress_IsStillAdmitted()
    {
        var table = new BleDeviceTable(_time);

        Hear(table, Temperature(Sensor, counter: 1), stableAddress: false).Should().NotBeNull();
    }

    [Fact]
    public void Beacon_WhoseDistanceEstimateMoves_IsPublishedOnTheRepublishIntervalWithTheLatestEstimate()
    {
        var table = new BleDeviceTable(_time, unchangedRepublishAfter: TimeSpan.FromSeconds(60));

        var first = Hear(table, Beacon(Tag, rssi: -59));
        var moved = Hear(table, Beacon(Tag, rssi: -75));
        _time.Advance(TimeSpan.FromSeconds(60));
        var afterInterval = Hear(table, Beacon(Tag, rssi: -100));

        first!.Value.Merged.Telemetry["distance"].Should().Be(1);
        moved!.Value.Merged.Telemetry["distance"].Should().Be(6);
        moved.Value.Publish.Should().BeFalse("the estimate follows the signal strength of every frame");
        afterInterval!.Value.Publish.Should().BeTrue();
        afterInterval.Value.Merged.Telemetry["distance"].Should().Be(53);
    }

    [Fact]
    public void Beacon_ThatChangesItsIdentity_IsPublishedAtOnce()
    {
        var table = new BleDeviceTable(_time, unchangedRepublishAfter: TimeSpan.FromSeconds(60));

        Hear(table, Beacon(Tag, rssi: -59));
        var changed = Hear(table, Beacon(Tag, rssi: -59, minor: 7));

        changed!.Value.Publish.Should().BeTrue();
    }

    private const string Tag = "C0:11:22:33:44:55";

    private static BluetoothAdvertisement Beacon(string address, short rssi, byte minor = 2) => new(
        address, "Tag", rssi,
        new Dictionary<ushort, byte[]>
        {
            [0x004C] =
            [
                0x02, 0x15, 0xE2, 0xC5, 0x6D, 0xB5, 0xDF, 0xFB, 0x48, 0xD2, 0xB0, 0x60, 0xD0, 0xF5, 0xA7, 0x10, 0x96, 0xE0,
                0x00, 0x01, 0x00, minor, 0xC5
            ]
        },
        new Dictionary<string, byte[]>(), DateTimeOffset.UnixEpoch);

    private static BluetoothAdvertisement Temperature(string address, byte counter) =>
        MiBeacon(address, [0x40, 0x20, 0x5B, 0x05, counter, 0x04, 0x10, 0x02, 0xFA, 0x00]);

    private static BluetoothAdvertisement EncryptedMiBeacon(string address) =>
        MiBeacon(address, [0x48, 0x20, 0x5B, 0x05, 0x01, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xAA, 0xBB]);
}
