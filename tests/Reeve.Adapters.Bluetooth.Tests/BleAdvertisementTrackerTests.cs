using AwesomeAssertions;
using Linux.Bluetooth;
using Tmds.DBus;
using Xunit;
using Reeve.Ble.Decoding;

namespace Reeve.Adapters.Bluetooth.Tests;

public class BleAdvertisementTrackerTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 7, 4, 12, 0, 0, TimeSpan.Zero);

    private static Device1Properties MakeProps(
        short rssi,
        string address = "AA:BB:CC:DD:EE:FF",
        string? name = "sensor",
        IDictionary<string, object>? serviceData = null,
        IDictionary<ushort, object>? manufacturerData = null)
        => new()
        {
            Address = address,
            Name = name!,
            RSSI = rssi,
            ServiceData = serviceData!,
            ManufacturerData = manufacturerData!,
        };

    private static PropertyChanges Changes(params string[] changedKeys)
        => new(changedKeys.Select(k => new KeyValuePair<string, object>(k, new object())).ToArray(), Array.Empty<string>());

    private static BleAdvertisementTracker NewTracker(List<BluetoothAdvertisement> sink, int minRssiDbm = -100)
        => new(minRssiDbm, sighting => sink.Add(sighting.Advertisement), () => FixedNow);


    [Fact]
    public async Task OnDeviceFound_EmitsInitialAdvertisement()
    {
        var emitted = new List<BluetoothAdvertisement>();
        var tracker = NewTracker(emitted);
        var device = new FakeBleDevice("dev0", MakeProps(rssi: -55, address: "11:22:33:44:55:66"));

        await tracker.OnDeviceFoundAsync(device);

        emitted.Should().HaveCount(1);
        emitted[0].Address.Should().Be("11:22:33:44:55:66");
        emitted[0].Rssi.Should().Be(-55);
    }

    [Fact]
    public async Task OnDeviceFound_SubscribesToPropertyChangesOnce()
    {
        var emitted = new List<BluetoothAdvertisement>();
        var tracker = NewTracker(emitted);
        var device = new FakeBleDevice("dev0", MakeProps(rssi: -55));

        await tracker.OnDeviceFoundAsync(device);

        device.WatchCallCount.Should().Be(1);
        tracker.WatcherCount.Should().Be(1);
    }

    [Fact]
    public async Task OnDeviceFound_SameDeviceRediscovered_SubscribesOnlyOnce()
    {
        var emitted = new List<BluetoothAdvertisement>();
        var tracker = NewTracker(emitted);
        var device = new FakeBleDevice("dev0", MakeProps(rssi: -55));

        await tracker.OnDeviceFoundAsync(device);
        await tracker.OnDeviceFoundAsync(device);

        device.WatchCallCount.Should().Be(1, because: "a device already being watched must not be subscribed twice");
        tracker.WatcherCount.Should().Be(1);
        device.Disposed.Should().BeFalse(because: "the wrapper handed over again is the one still watched");
    }


    [Fact]
    public async Task PropertyChange_ServiceData_ReemitsFreshAdvertisement()
    {
        var emitted = new List<BluetoothAdvertisement>();
        var tracker = NewTracker(emitted);
        var svc0 = new Dictionary<string, object> { ["0000181a-0000-1000-8000-00805f9b34fb"] = new byte[] { 0x01 } };
        var device = new FakeBleDevice("dev0", MakeProps(rssi: -55, serviceData: svc0));
        await tracker.OnDeviceFoundAsync(device);

        var svc1 = new Dictionary<string, object> { ["0000181a-0000-1000-8000-00805f9b34fb"] = new byte[] { 0x02, 0x03 } };
        device.Current = MakeProps(rssi: -61, serviceData: svc1);

        await tracker.OnPropertyChangeAsync(device, Changes("ServiceData", "RSSI"));

        emitted.Should().HaveCount(2);
        emitted[1].Rssi.Should().Be(-61);
        emitted[1].ServiceData.Should().ContainKey("0000181a-0000-1000-8000-00805f9b34fb");
        emitted[1].ServiceData["0000181a-0000-1000-8000-00805f9b34fb"].Should().Equal(new byte[] { 0x02, 0x03 });
    }

    [Fact]
    public async Task PropertyChange_ManufacturerData_Reemits()
    {
        var emitted = new List<BluetoothAdvertisement>();
        var tracker = NewTracker(emitted);
        var device = new FakeBleDevice("dev0", MakeProps(rssi: -55));
        await tracker.OnDeviceFoundAsync(device);

        device.Current = MakeProps(rssi: -55,
            manufacturerData: new Dictionary<ushort, object> { [0x0499] = new byte[] { 0x10, 0x20 } });
        await tracker.OnPropertyChangeAsync(device, Changes("ManufacturerData"));

        emitted.Should().HaveCount(2);
        emitted[1].ManufacturerData.Should().ContainKey(0x0499);
    }

    [Fact]
    public async Task PropertyChange_RssiOnly_Reemits()
    {
        var emitted = new List<BluetoothAdvertisement>();
        var tracker = NewTracker(emitted);
        var device = new FakeBleDevice("dev0", MakeProps(rssi: -55));
        await tracker.OnDeviceFoundAsync(device);

        device.Current = MakeProps(rssi: -70);
        await tracker.OnPropertyChangeAsync(device, Changes("RSSI"));

        emitted.Should().HaveCount(2);
        emitted[1].Rssi.Should().Be(-70);
    }

    [Fact]
    public async Task PropertyChange_IrrelevantProperties_DoesNotReemit()
    {
        var emitted = new List<BluetoothAdvertisement>();
        var tracker = NewTracker(emitted);
        var device = new FakeBleDevice("dev0", MakeProps(rssi: -55));
        await tracker.OnDeviceFoundAsync(device);

        await tracker.OnPropertyChangeAsync(device, Changes("Connected", "ServicesResolved", "Name", "Alias", "TxPower"));

        emitted.Should().HaveCount(1, because: "only ServiceData/ManufacturerData/RSSI carry advertisement payloads");
    }

    [Fact]
    public async Task PropertyChange_BelowMinRssi_DoesNotEmit()
    {
        var emitted = new List<BluetoothAdvertisement>();
        var tracker = NewTracker(emitted, minRssiDbm: -80);
        var device = new FakeBleDevice("dev0", MakeProps(rssi: -55));
        await tracker.OnDeviceFoundAsync(device);

        device.Current = MakeProps(rssi: -95);
        await tracker.OnPropertyChangeAsync(device, Changes("ServiceData", "RSSI"));

        emitted.Should().HaveCount(1, because: "the MinRssiDbm filter must be respected on re-emit too");
    }


    [Fact]
    public async Task SubscribedHandler_OnPropertyChangeSignal_Reemits()
    {
        var emitted = new List<BluetoothAdvertisement>();
        var tracker = NewTracker(emitted);
        var device = new FakeBleDevice("dev0", MakeProps(rssi: -55));
        await tracker.OnDeviceFoundAsync(device);

        device.Current = MakeProps(rssi: -60,
            serviceData: new Dictionary<string, object> { ["svc"] = new byte[] { 0x09 } });
        device.RaiseChange(Changes("ServiceData"));

        emitted.Should().HaveCount(2, because: "OnDeviceFound must wire the PropertiesChanged handler to the re-emit path");
    }


    [Fact]
    public async Task Dispose_DisposesAllWatchers()
    {
        var emitted = new List<BluetoothAdvertisement>();
        var tracker = NewTracker(emitted);
        var d1 = new FakeBleDevice("dev1", MakeProps(rssi: -50));
        var d2 = new FakeBleDevice("dev2", MakeProps(rssi: -50, address: "22:22:22:22:22:22"));
        await tracker.OnDeviceFoundAsync(d1);
        await tracker.OnDeviceFoundAsync(d2);

        tracker.Dispose();

        d1.LastWatcher!.Disposed.Should().BeTrue();
        d2.LastWatcher!.Disposed.Should().BeTrue();
        tracker.WatcherCount.Should().Be(0);
    }

    [Fact]
    public async Task PropertyChange_AfterDispose_DoesNotEmit()
    {
        var emitted = new List<BluetoothAdvertisement>();
        var tracker = NewTracker(emitted);
        var device = new FakeBleDevice("dev0", MakeProps(rssi: -55));
        await tracker.OnDeviceFoundAsync(device);

        tracker.Dispose();
        device.Current = MakeProps(rssi: -60);
        device.RaiseChange(Changes("ServiceData"));

        emitted.Should().HaveCount(1);
    }


    [Fact]
    public async Task DeviceRemovedByBlueZ_DropsItsWatch_AndIsWatchedAgainWhenFoundAgain()
    {
        var emitted = new List<BluetoothAdvertisement>();
        var tracker = NewTracker(emitted);
        var device = new FakeBleDevice("dev0", MakeProps(rssi: -55));
        await tracker.OnDeviceFoundAsync(device);
        var first = device.LastWatcher!;

        tracker.OnDeviceRemoved("dev0");

        first.Disposed.Should().BeTrue();
        tracker.WatcherCount.Should().Be(0);
        device.RemoveCallCount.Should().Be(0, because: "BlueZ already removed the object");

        await tracker.OnDeviceFoundAsync(device);
        device.WatchCallCount.Should().Be(2);
        tracker.WatcherCount.Should().Be(1);
    }

    [Fact]
    public async Task Sweep_ForgetsIdleDevices_AndKeepsDevicesStillAdvertising()
    {
        var time = new ManualTimeProvider();
        var tracker = new BleAdvertisementTracker(-100, _ => { }, () => FixedNow, time, idleTimeout: TimeSpan.FromMinutes(10));
        var idle = new FakeBleDevice("idle", MakeProps(rssi: -50));
        var live = new FakeBleDevice("live", MakeProps(rssi: -50, address: "22:22:22:22:22:22"));
        await tracker.OnDeviceFoundAsync(idle);
        await tracker.OnDeviceFoundAsync(live);

        time.Advance(TimeSpan.FromMinutes(8));
        live.RaiseChange(Changes("RSSI"));
        time.Advance(TimeSpan.FromMinutes(8));
        await tracker.SweepAsync();

        idle.RemoveCallCount.Should().Be(1);
        idle.LastWatcher!.Disposed.Should().BeTrue();
        idle.Disposed.Should().BeTrue();
        live.RemoveCallCount.Should().Be(0);
        live.LastWatcher!.Disposed.Should().BeFalse();
        tracker.WatcherCount.Should().Be(1);
    }

    [Fact]
    public async Task EveryWrapperTheTrackerDoesNotKeep_IsDisposed_SoItsOwnWatchIsReleased()
    {
        var tracker = NewTracker(new List<BluetoothAdvertisement>());
        var kept = new FakeBleDevice("dev0", MakeProps(rssi: -55));
        var duplicate = new FakeBleDevice("dev0", MakeProps(rssi: -55));

        await tracker.OnDeviceFoundAsync(kept);
        await tracker.OnDeviceFoundAsync(duplicate);

        duplicate.Disposed.Should().BeTrue();
        kept.Disposed.Should().BeFalse();

        tracker.OnDeviceRemoved("dev0");
        kept.Disposed.Should().BeTrue();

        tracker.Dispose();
        var late = new FakeBleDevice("dev1", MakeProps(rssi: -55));
        await tracker.OnDeviceFoundAsync(late);
        late.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task Sweep_KeepsTheWatch_WhenRemovingTheObjectFails()
    {
        var time = new ManualTimeProvider();
        var tracker = new BleAdvertisementTracker(-100, _ => { }, () => FixedNow, time, idleTimeout: TimeSpan.FromMinutes(10));
        var device = new FakeBleDevice("busy", MakeProps(rssi: -50)) { RemoveFails = new TimeoutException() };
        await tracker.OnDeviceFoundAsync(device);

        time.Advance(TimeSpan.FromMinutes(11));
        await tracker.SweepAsync();

        device.LastWatcher!.Disposed.Should().BeFalse(because: "its object may still exist and would never be found again");
        device.Disposed.Should().BeFalse();
        tracker.WatcherCount.Should().Be(1);
    }

    [Fact]
    public async Task FullTracker_NeverMakesRoomWithADeviceBlueZKeeps()
    {
        var time = new ManualTimeProvider();
        var tracker = new BleAdvertisementTracker(-100, _ => { }, () => FixedNow, time, capacity: 2);
        var paired = new FakeBleDevice("paired", MakeProps(rssi: -50)) { Removable = false };
        var devices = Enumerable.Range(0, 5).Select(i => new FakeBleDevice($"d{i}", MakeProps(rssi: -50))).ToList();

        await tracker.OnDeviceFoundAsync(paired);
        foreach (var device in devices)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await tracker.OnDeviceFoundAsync(device);
        }

        paired.LastWatcher!.Disposed.Should().BeFalse();
        paired.RemoveCallCount.Should().Be(1, because: "once kept by BlueZ it is no longer picked to make room");
        tracker.WatcherCount.Should().Be(2);
        devices[^1].LastWatcher!.Disposed.Should().BeFalse();
    }

    [Fact]
    public async Task Sweep_KeepsTheWatchOfADeviceBlueZWillNotRemove()
    {
        var time = new ManualTimeProvider();
        var tracker = new BleAdvertisementTracker(-100, _ => { }, () => FixedNow, time, idleTimeout: TimeSpan.FromMinutes(10));
        var paired = new FakeBleDevice("paired", MakeProps(rssi: -50)) { Removable = false };
        await tracker.OnDeviceFoundAsync(paired);

        time.Advance(TimeSpan.FromMinutes(11));
        await tracker.SweepAsync();

        paired.LastWatcher!.Disposed.Should().BeFalse(because: "its object stays, so it would never be found and watched again");
        tracker.WatcherCount.Should().Be(1);
    }

    [Fact]
    public async Task FullTracker_ForgetsTheLeastRecentlyHeardDevice_ToWatchANewOne()
    {
        var time = new ManualTimeProvider();
        var tracker = new BleAdvertisementTracker(-100, _ => { }, () => FixedNow, time, capacity: 2);
        var oldest = new FakeBleDevice("d1", MakeProps(rssi: -50));
        var newer = new FakeBleDevice("d2", MakeProps(rssi: -50));
        await tracker.OnDeviceFoundAsync(oldest);
        time.Advance(TimeSpan.FromSeconds(1));
        await tracker.OnDeviceFoundAsync(newer);
        time.Advance(TimeSpan.FromSeconds(1));

        var incoming = new FakeBleDevice("d3", MakeProps(rssi: -50));
        await tracker.OnDeviceFoundAsync(incoming);

        tracker.WatcherCount.Should().Be(2);
        oldest.LastWatcher!.Disposed.Should().BeTrue();
        oldest.RemoveCallCount.Should().Be(1);
        newer.LastWatcher!.Disposed.Should().BeFalse();
        incoming.WatchCallCount.Should().Be(1);
    }

    [Fact]
    public async Task Sighting_ReportsWhetherTheAddressSurvivesRotation()
    {
        var sightings = new List<BleSighting>();
        var tracker = new BleAdvertisementTracker(-100, sightings.Add, () => FixedNow);
        var publicDevice = new FakeBleDevice("pub", MakeProps(rssi: -50, address: "A4:C1:38:00:00:01"));
        publicDevice.Current.AddressType = "public";
        var privateDevice = new FakeBleDevice("rpa", MakeProps(rssi: -50, address: "5A:11:22:33:44:55"));
        privateDevice.Current.AddressType = "random";

        await tracker.OnDeviceFoundAsync(publicDevice);
        await tracker.OnDeviceFoundAsync(privateDevice);

        sightings.Select(s => s.StableAddress).Should().Equal(true, false);
    }

    [Theory]
    [InlineData("A4:C1:38:00:00:01", "public", true)]
    [InlineData("C4:11:22:33:44:55", "random", true)]
    [InlineData("5A:11:22:33:44:55", "random", false)]
    [InlineData("1A:11:22:33:44:55", "random", false)]
    [InlineData("5A:11:22:33:44:55", null, true)]
    public void IsStableAddress_KeepsPublicAndStaticRandom_AndRejectsPrivate(string address, string? type, bool stable)
    {
        BleSighting.IsStableAddress(address, type).Should().Be(stable);
    }

    [Fact]
    public void ShouldReemit_TrueWhenAdvertisementFieldChanged()
    {
        BleAdvertisementTracker.ShouldReemit(Changes("ServiceData")).Should().BeTrue();
        BleAdvertisementTracker.ShouldReemit(Changes("ManufacturerData")).Should().BeTrue();
        BleAdvertisementTracker.ShouldReemit(Changes("RSSI")).Should().BeTrue();
        BleAdvertisementTracker.ShouldReemit(Changes("Name", "Connected", "RSSI")).Should().BeTrue();
    }

    [Fact]
    public void ShouldReemit_FalseWhenNoAdvertisementFieldChanged()
    {
        BleAdvertisementTracker.ShouldReemit(Changes("Connected", "ServicesResolved", "Name", "Alias", "TxPower"))
            .Should().BeFalse();
        BleAdvertisementTracker.ShouldReemit(Changes()).Should().BeFalse();
    }

    [Fact]
    public void BuildAdvertisement_BelowMinRssi_ReturnsNull()
    {
        var adv = BleAdvertisementTracker.BuildAdvertisement(MakeProps(rssi: -95), minRssiDbm: -80, FixedNow);
        adv.Should().BeNull();
    }

    [Fact]
    public void BuildAdvertisement_MapsAddressRssiAndPayloadDictionaries()
    {
        var props = MakeProps(
            rssi: -42,
            address: "AB:CD:EF:00:11:22",
            name: "thermo",
            serviceData: new Dictionary<string, object> { ["svc"] = new byte[] { 1, 2 } },
            manufacturerData: new Dictionary<ushort, object> { [0x0499] = new byte[] { 3, 4 } });

        var adv = BleAdvertisementTracker.BuildAdvertisement(props, minRssiDbm: -100, FixedNow);

        adv.Should().NotBeNull();
        adv!.Address.Should().Be("AB:CD:EF:00:11:22");
        adv.Name.Should().Be("thermo");
        adv.Rssi.Should().Be(-42);
        adv.Timestamp.Should().Be(FixedNow);
        adv.ServiceData["svc"].Should().Equal(new byte[] { 1, 2 });
        adv.ManufacturerData[0x0499].Should().Equal(new byte[] { 3, 4 });
    }

    [Fact]
    public void BuildAdvertisement_NullPayloadDictionaries_YieldEmptyNotNull()
    {
        var adv = BleAdvertisementTracker.BuildAdvertisement(MakeProps(rssi: -42), minRssiDbm: -100, FixedNow);

        adv.Should().NotBeNull();
        adv!.ManufacturerData.Should().NotBeNull().And.BeEmpty();
        adv.ServiceData.Should().NotBeNull().And.BeEmpty();
    }

    private sealed class FakeWatcher : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeBleDevice : IBleDevice
    {
        public string Key { get; }
        public Device1Properties Current { get; set; }
        public int WatchCallCount { get; private set; }
        public FakeWatcher? LastWatcher { get; private set; }
        private Action<PropertyChanges>? _handler;

        public FakeBleDevice(string key, Device1Properties initial)
        {
            Key = key;
            Current = initial;
        }

        public Task<Device1Properties> GetPropertiesAsync() => Task.FromResult(Current);

        public Task<IDisposable> WatchPropertiesAsync(Action<PropertyChanges> handler)
        {
            WatchCallCount++;
            _handler = handler;
            LastWatcher = new FakeWatcher();
            return Task.FromResult<IDisposable>(LastWatcher);
        }

        public bool Removable { get; set; } = true;
        public Exception? RemoveFails { get; set; }
        public int RemoveCallCount { get; private set; }
        public bool Disposed { get; private set; }

        public Task<bool> TryRemoveAsync()
        {
            RemoveCallCount++;
            return RemoveFails is { } failure ? Task.FromException<bool>(failure) : Task.FromResult(Removable);
        }

        public void Dispose() => Disposed = true;

        public void RaiseChange(PropertyChanges changes)
        {
            if (LastWatcher is { Disposed: false })
                _handler?.Invoke(changes);
        }
    }
}
