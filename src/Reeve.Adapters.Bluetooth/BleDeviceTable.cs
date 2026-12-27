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

    public BleDeviceTable(TimeProvider? time = null, TimeSpan? forgetAfter = null, int capacity = DefaultCapacity,
        TimeSpan? unchangedRepublishAfter = null)
    {
        _time = time ?? TimeProvider.System;
        _forgetAfter = ToTimestampUnits(forgetAfter ?? DefaultForgetAfter);
        _capacity = Math.Max(1, capacity);
        _unchangedRepublishAfter = ToTimestampUnits(unchangedRepublishAfter ?? DefaultUnchangedRepublishAfter);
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

                if (_entries.Count >= _capacity)
                {
                    EvictLeastRecentlyHeard();
                }

                entry = new Entry();
                _entries[address] = entry;
                isNew = true;
            }

            var returning = entry.Offline;
            entry.Offline = false;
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
            if (key != IbeaconDecoder.DistanceKey && !Equals(value, other)) return false;
        }

        return true;
    }

    public void Remember(string address, DiscoveredDeviceMessage discovery)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(address, out var entry)) entry.Discovered = discovery;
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

    public IReadOnlyList<DeviceStateMessage> Sweep(TimeSpan offlineAfter, Func<string, DeviceStateMessage> offlineState)
    {
        var now = _time.GetTimestamp();
        var offline = ToTimestampUnits(offlineAfter);
        var wentOffline = new List<DeviceStateMessage>();
        lock (_gate)
        {
            foreach (var (address, entry) in _entries.ToArray())
            {
                var silent = now - entry.LastHeard;
                if (silent > _forgetAfter)
                {
                    _entries.Remove(address);
                }
                else if (!entry.Offline && silent > offline)
                {
                    entry.Offline = true;
                    entry.LastState = offlineState(address);
                    wentOffline.Add(entry.LastState);
                }
            }
        }

        return wentOffline;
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

    private void EvictLeastRecentlyHeard()
    {
        string? oldest = null;
        var oldestHeard = long.MaxValue;
        foreach (var (address, entry) in _entries)
        {
            if (entry.LastHeard < oldestHeard)
            {
                oldest = address;
                oldestHeard = entry.LastHeard;
            }
        }

        if (oldest is not null) _entries.Remove(oldest);
    }

    private long ToTimestampUnits(TimeSpan span) => (long)(span.TotalSeconds * _time.TimestampFrequency);
}
