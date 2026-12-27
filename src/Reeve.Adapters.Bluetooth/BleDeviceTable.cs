using System.Buffers.Binary;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Ble.Decoding;

namespace Reeve.Adapters.Bluetooth;

internal sealed class BleDeviceTable
{
    internal static readonly TimeSpan DefaultForgetAfter = TimeSpan.FromHours(24);
    internal const int DefaultCapacity = 512;
    internal static readonly TimeSpan DefaultUnchangedRepublishAfter = TimeSpan.FromSeconds(60);

    private const string MiServiceUuid = "0000fe95-0000-1000-8000-00805f9b34fb";

    private sealed class Entry
    {
        public readonly BleTelemetryAccumulator Accumulator = new();
        public DiscoveredDeviceMessage? Discovered;
        public DeviceStateMessage? LastState;
        public long FrameCounter;
        public long LastHeard;
        public bool Offline;
        public IReadOnlyDictionary<string, object>? PublishedTelemetry;
        public long PublishedAt;
    }

    internal readonly record struct Heard(MergedState Merged, bool Announce, bool Publish, long SequenceNumber);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private readonly long _forgetAfter;
    private readonly int _capacity;
    private readonly long _unchangedRepublishAfter;
    private bool _unsaved;
    private bool _refused;
    private bool _connected;

    public BleDeviceTable(TimeProvider? time = null, TimeSpan? forgetAfter = null, int capacity = DefaultCapacity,
        TimeSpan? unchangedRepublishAfter = null)
    {
        _time = time ?? TimeProvider.System;
        _forgetAfter = ToTimestampUnits(forgetAfter ?? DefaultForgetAfter);
        _capacity = Math.Max(1, capacity);
        _unchangedRepublishAfter = ToTimestampUnits(unchangedRepublishAfter ?? DefaultUnchangedRepublishAfter);
    }

    public bool Connected
    {
        get => Volatile.Read(ref _connected);
        set => Volatile.Write(ref _connected, value);
    }

    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    public static bool Admits(BleSighting sighting, DeviceData data) =>
        (data.Capabilities.Length > 0 && (sighting.StableAddress || !IsBeacon(data)))
        || IsEncryptedMiBeaconSensor(sighting.Advertisement);

    private static bool IsBeacon(DeviceData data) => data.Capabilities.Contains(IbeaconDecoder.Capability);

    private static bool IsEncryptedMiBeaconSensor(BluetoothAdvertisement adv)
    {
        if (!adv.ServiceData.TryGetValue(MiServiceUuid, out var data) || data.Length < 5)
        {
            return false;
        }

        var frameControl = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0, 2));
        return (frameControl & 0x08) != 0 && (frameControl & 0x40) != 0;
    }

    public Heard? Hear(string address, DeviceData data, bool admit)
    {
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            var isNew = false;
            if (!_entries.TryGetValue(address, out var entry))
            {
                if (!admit)
                {
                    return null;
                }

                if (_entries.Count >= _capacity && !EvictOffline())
                {
                    _refused = true;
                    return null;
                }

                entry = new Entry();
                _entries[address] = entry;
                isNew = true;
            }

            var returning = entry.Offline;
            entry.Offline = false;
            _unsaved |= returning;
            entry.LastHeard = now;
            var merged = entry.Accumulator.Merge(address, data);
            var announce = isNew || returning || merged.CapsGrew;
            var publish = announce
                || entry.PublishedTelemetry is not { } published
                || !SameTelemetry(published, merged.Telemetry)
                || now - entry.PublishedAt >= _unchangedRepublishAfter;
            if (publish)
            {
                entry.PublishedTelemetry = merged.Telemetry;
                entry.PublishedAt = now;
            }

            return new Heard(merged, announce, publish, ++entry.FrameCounter);
        }
    }

    private static bool SameTelemetry(IReadOnlyDictionary<string, object> a, IReadOnlyDictionary<string, object> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (key, value) in a)
        {
            if (!b.TryGetValue(key, out var other)) return false;
            if (!IbeaconDecoder.DetailKeys.Contains(key) && !Equals(value, other)) return false;
        }

        return true;
    }

    public void Remember(string address, DiscoveredDeviceMessage discovery)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(address, out var entry)) return;
            entry.Discovered = discovery;
            _unsaved = true;
        }
    }

    public void Record(string address, DeviceStateMessage state)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(address, out var entry)) entry.LastState = state;
        }
    }

    public void ForgetReadings(string address)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(address, out var entry)) return;
            entry.Accumulator.Forget(address);
            entry.PublishedTelemetry = null;
            entry.LastState = null;
        }
    }

    public DeviceData KeepSensorIdentity(string address, DeviceData data)
    {
        if (data.Vendor != IbeaconDecoder.VendorName) return data;
        lock (_gate)
        {
            return _entries.TryGetValue(address, out var entry) && entry.Discovered is { } known && known.Vendor != data.Vendor
                ? data with { Vendor = known.Vendor, ProductId = known.ProductId, FriendlyName = known.FriendlyName }
                : data;
        }
    }

    public IReadOnlyList<DeviceStateMessage> Sweep(TimeSpan offlineAfter, DateTimeOffset sweptAt)
    {
        var now = _time.GetTimestamp();
        var offline = Math.Min(ToTimestampUnits(offlineAfter), _forgetAfter);
        var wentOffline = new List<DeviceStateMessage>();
        lock (_gate)
        {
            foreach (var (address, entry) in _entries.ToArray())
            {
                var silent = now - entry.LastHeard;
                if (!entry.Offline && silent > offline)
                {
                    entry.Offline = true;
                    entry.LastState = OfflineState(address, entry, sweptAt);
                    wentOffline.Add(entry.LastState);
                    _unsaved = true;
                }

                if (Connected && silent > _forgetAfter)
                {
                    _entries.Remove(address);
                    _unsaved = true;
                }
            }
        }

        return wentOffline;
    }

    private static DeviceStateMessage OfflineState(string address, Entry entry, DateTimeOffset sweptAt)
    {
        if (entry.Discovered?.Capabilities?.Contains(IbeaconDecoder.Capability) != true)
        {
            return new DeviceStateMessage(address, new Dictionary<string, object> { ["online"] = false }, Timestamp: sweptAt);
        }

        var telemetry = new Dictionary<string, object>(entry.PublishedTelemetry ?? new Dictionary<string, object>())
        {
            [IbeaconDecoder.PresenceKey] = false
        };
        telemetry.Remove(IbeaconDecoder.DistanceKey);
        return new DeviceStateMessage(address, telemetry, Timestamp: sweptAt);
    }

    public bool TakeRefused()
    {
        lock (_gate)
        {
            var refused = _refused;
            _refused = false;
            return refused;
        }
    }

    public void Restore(SnapshotPayload saved)
    {
        var now = _time.GetTimestamp();
        var offline = saved.States.ToDictionary(s => s.ExternalId, StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var device in saved.Devices)
            {
                var state = offline.GetValueOrDefault(device.ExternalId);
                var entry = new Entry { Discovered = device, LastState = state, Offline = state is not null, LastHeard = now };
                entry.Accumulator.Merge(device.ExternalId, new DeviceData(
                    device.Vendor, device.ProductId, device.FriendlyName, new Dictionary<string, object>(), device.Capabilities ?? []));
                _entries[device.ExternalId] = entry;
            }
        }
    }

    public SnapshotPayload? TakeUnsaved()
    {
        lock (_gate)
        {
            if (!_unsaved) return null;
            _unsaved = false;
            var announced = _entries.Values.Where(e => e.Discovered is not null).ToArray();
            return new SnapshotPayload(
                announced.Select(e => e.Discovered!).ToArray(),
                announced.Where(e => e.Offline).Select(e => e.LastState).OfType<DeviceStateMessage>().ToArray());
        }
    }

    public void MarkUnsaved()
    {
        lock (_gate) _unsaved = true;
    }

    public SnapshotPayload Snapshot()
    {
        lock (_gate)
        {
            return new SnapshotPayload(
                _entries.Values.Select(e => e.Discovered).OfType<DiscoveredDeviceMessage>().ToArray(),
                _entries.Values.Select(e => e.LastState).OfType<DeviceStateMessage>().ToArray());
        }
    }

    private bool EvictOffline()
    {
        if (!Connected) return false;

        string? oldest = null;
        var oldestHeard = long.MaxValue;
        foreach (var (address, entry) in _entries)
        {
            if (entry.Offline && entry.LastHeard < oldestHeard)
            {
                oldest = address;
                oldestHeard = entry.LastHeard;
            }
        }

        if (oldest is null) return false;
        _unsaved = true;
        return _entries.Remove(oldest);
    }

    private long ToTimestampUnits(TimeSpan span) => (long)(span.TotalSeconds * _time.TimestampFrequency);
}
