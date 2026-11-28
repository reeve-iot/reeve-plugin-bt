using System.Collections.Concurrent;

namespace Reeve.Ble.Decoding;

/// <summary>Rotating-telemetry accumulator: sensors rotate a single value across advertisements, so publishing
/// only the current frame would flap state and wipe readings on a bare frame. Thread-safe, keyed by MAC — one instance per plugin instance, surviving reconnects.</summary>
public sealed class BleTelemetryAccumulator
{
    public static readonly TimeSpan DefaultIdleTtl = TimeSpan.FromHours(1);
    public const int DefaultCapacity = 4096;

    private sealed class DeviceState(long lastSeen)
    {
        public readonly Dictionary<string, object> Telemetry = new();
        public readonly HashSet<string> Capabilities = new(StringComparer.Ordinal);
        public long LastSeen = lastSeen;
    }

    private readonly ConcurrentDictionary<string, DeviceState> _devices = new();
    private readonly TimeProvider _time;
    private readonly long _idleTtl;
    private readonly int _capacity;
    private long _nextSweep;

    public BleTelemetryAccumulator() : this(null)
    {
    }

    public BleTelemetryAccumulator(TimeProvider? timeProvider, TimeSpan? idleTtl = null, int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        var ttl = idleTtl ?? DefaultIdleTtl;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero, nameof(idleTtl));
        _time = timeProvider ?? TimeProvider.System;
        _idleTtl = (long)(ttl.TotalSeconds * _time.TimestampFrequency);
        _capacity = capacity;
        _nextSweep = _time.GetTimestamp() + _idleTtl / 4;
    }

    /// <summary>The number of devices currently holding accumulated state.</summary>
    public int Count => _devices.Count;

    /// <summary>Drops a device's accumulated state, for a host that knows it is gone; its next frame starts fresh.</summary>
    public bool Forget(string address) => _devices.TryRemove(address, out _);

    /// <summary>Merges <paramref name="data"/> into the device's latest-per-key snapshot — an empty frame is a
    /// no-op and never wipes — and unions capabilities, returning a stable copy plus whether a capability was added.</summary>
    public MergedState Merge(string address, DeviceData data)
    {
        var now = _time.GetTimestamp();
        var isNew = false;
        if (!_devices.TryGetValue(address, out var state))
        {
            if (data.Telemetry.Count == 0 && data.Capabilities.Length == 0)
            {
                return new MergedState(new Dictionary<string, object>(), Array.Empty<string>(), false);
            }

            var created = new DeviceState(now);
            state = _devices.GetOrAdd(address, created);
            isNew = ReferenceEquals(state, created);
        }

        MergedState merged;

        lock (state)
        {
            state.LastSeen = now;
            foreach (var kv in data.Telemetry)
            {
                state.Telemetry[kv.Key] = kv.Value;
            }

            var before = state.Capabilities.Count;
            foreach (var c in data.Capabilities)
            {
                state.Capabilities.Add(c);
            }

            var capsGrew = state.Capabilities.Count != before;

            merged = new MergedState(
                new Dictionary<string, object>(state.Telemetry),
                state.Capabilities.ToArray(),
                capsGrew);
        }

        if (isNew && _devices.Count > _capacity)
        {
            Trim(now);
        }
        else if (now >= Interlocked.Read(ref _nextSweep))
        {
            Interlocked.Exchange(ref _nextSweep, now + _idleTtl / 4);
            EvictIdle(now);
        }

        return merged;
    }

    private static long LastSeen(DeviceState state)
    {
        lock (state)
        {
            return state.LastSeen;
        }
    }

    private void EvictIdle(long now)
    {
        foreach (var kv in _devices)
        {
            if (now - LastSeen(kv.Value) > _idleTtl)
            {
                _devices.TryRemove(kv);
            }
        }
    }

    private void Trim(long now)
    {
        EvictIdle(now);
        var excess = _devices.Count - _capacity;
        if (excess <= 0)
        {
            return;
        }

        foreach (var kv in _devices.Select(kv => (kv, seen: LastSeen(kv.Value))).OrderBy(x => x.seen).Take(excess).ToList())
        {
            _devices.TryRemove(kv.kv);
        }
    }
}

public readonly record struct MergedState(
    IReadOnlyDictionary<string, object> Telemetry,
    IReadOnlyCollection<string> Capabilities,
    bool CapsGrew);
