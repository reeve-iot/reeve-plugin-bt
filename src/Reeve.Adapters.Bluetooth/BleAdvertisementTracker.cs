using Linux.Bluetooth;
using Tmds.DBus;
using Reeve.Ble.Decoding;

namespace Reeve.Adapters.Bluetooth;

internal sealed class BleAdvertisementTracker : IDisposable
{
    internal static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(10);

    internal const int DefaultCapacity = 400;

    private static readonly HashSet<string> AdvertisementProperties = new(StringComparer.Ordinal)
    {
        "ServiceData", "ManufacturerData", "RSSI"
    };

    private sealed class Watch(IBleDevice device, IDisposable subscription, long lastHeard)
    {
        public readonly IBleDevice Device = device;
        public readonly IDisposable Subscription = subscription;
        public long LastHeard = lastHeard;
        public bool Pinned;
    }

    private readonly int _minRssiDbm;
    private readonly Action<BleSighting> _emit;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeProvider _time;
    private readonly long _idleTimeout;
    private readonly int _capacity;

    private readonly object _gate = new();
    private readonly Dictionary<string, Watch> _watchers = new();
    private volatile bool _disposed;

    public BleAdvertisementTracker(int minRssiDbm, Action<BleSighting> emit, Func<DateTimeOffset>? clock = null,
        TimeProvider? time = null, TimeSpan? idleTimeout = null, int capacity = DefaultCapacity)
    {
        _minRssiDbm = minRssiDbm;
        _emit = emit;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _time = time ?? TimeProvider.System;
        _idleTimeout = (long)((idleTimeout ?? DefaultIdleTimeout).TotalSeconds * _time.TimestampFrequency);
        _capacity = Math.Max(1, capacity);
    }

    public int WatcherCount
    {
        get { lock (_gate) return _watchers.Count; }
    }

    public async Task OnDeviceFoundAsync(IBleDevice device)
    {
        var kept = false;
        List<Watch> displaced = [];
        try
        {
            if (_disposed) return;

            var props = await device.GetPropertiesAsync().ConfigureAwait(false);
            EmitFrom(props);

            if (Touch(device.Key)) return;

            var subscription = await device.WatchPropertiesAsync(changes =>
            {
                _ = OnPropertyChangeAsync(device, changes);
            }).ConfigureAwait(false);

            lock (_gate)
            {
                if (!_disposed && !_watchers.ContainsKey(device.Key))
                {
                    displaced = TakeRoom();
                    _watchers[device.Key] = new Watch(device, subscription, _time.GetTimestamp());
                    kept = true;
                }
            }

            if (!kept)
            {
                SafeDispose(subscription);
            }
        }
        finally
        {
            if (!kept && !IsHeld(device))
            {
                SafeDispose(device);
            }
        }

        foreach (var watch in displaced)
        {
            await ForgetAsync(watch).ConfigureAwait(false);
        }
    }

    public async Task OnPropertyChangeAsync(IBleDevice device, PropertyChanges changes)
    {
        if (_disposed || !ShouldReemit(changes)) return;
        Touch(device.Key);

        try
        {
            var props = await device.GetPropertiesAsync().ConfigureAwait(false);
            EmitFrom(props);
        }
        catch
        {
        }
    }

    public void OnDeviceRemoved(string key)
    {
        Watch? removed;
        lock (_gate)
        {
            if (!_watchers.Remove(key, out removed)) return;
        }

        Release(removed);
    }

    public async Task SweepAsync()
    {
        var now = _time.GetTimestamp();
        List<Watch> idle;
        lock (_gate)
        {
            if (_disposed) return;
            idle = _watchers.Values.Where(w => now - w.LastHeard > _idleTimeout).ToList();
            foreach (var watch in idle)
            {
                _watchers.Remove(watch.Device.Key);
            }
        }

        foreach (var watch in idle)
        {
            await ForgetAsync(watch).ConfigureAwait(false);
        }
    }

    private async Task ForgetAsync(Watch watch)
    {
        bool? removed;
        try
        {
            removed = await watch.Device.TryRemoveAsync().ConfigureAwait(false);
        }
        catch
        {
            removed = null;
        }

        if (removed == true)
        {
            Release(watch);
            return;
        }

        bool kept;
        lock (_gate)
        {
            kept = !_disposed && _watchers.TryAdd(watch.Device.Key, watch);
            if (kept)
            {
                watch.LastHeard = _time.GetTimestamp();
                watch.Pinned = removed == false;
            }
        }

        if (!kept)
        {
            Release(watch);
        }
    }

    private bool IsHeld(IBleDevice device)
    {
        lock (_gate)
        {
            return _watchers.TryGetValue(device.Key, out var watch) && ReferenceEquals(watch.Device, device);
        }
    }

    private bool Touch(string key)
    {
        lock (_gate)
        {
            if (!_watchers.TryGetValue(key, out var watch)) return false;
            watch.LastHeard = _time.GetTimestamp();
            return true;
        }
    }

    private List<Watch> TakeRoom()
    {
        var taken = new List<Watch>();
        while (_watchers.Count >= _capacity)
        {
            Watch? oldest = null;
            foreach (var watch in _watchers.Values)
            {
                if (!watch.Pinned && (oldest is null || watch.LastHeard < oldest.LastHeard)) oldest = watch;
            }

            if (oldest is null) break;
            _watchers.Remove(oldest.Device.Key);
            taken.Add(oldest);
        }

        return taken;
    }

    private void EmitFrom(Device1Properties props)
    {
        var adv = BuildAdvertisement(props, _minRssiDbm, _clock());
        if (adv != null)
        {
            _emit(new BleSighting(adv, BleSighting.IsStableAddress(props.Address, props.AddressType)));
        }
    }

    public static bool ShouldReemit(PropertyChanges changes)
    {
        foreach (var kv in changes.Changed)
        {
            if (AdvertisementProperties.Contains(kv.Key))
            {
                return true;
            }
        }
        return false;
    }

    public static BluetoothAdvertisement? BuildAdvertisement(Device1Properties props, int minRssiDbm, DateTimeOffset timestamp)
    {
        if (props.RSSI < minRssiDbm)
        {
            return null;
        }

        return new BluetoothAdvertisement(
            props.Address,
            props.Name,
            props.RSSI,
            props.ManufacturerData?.ToDictionary(x => x.Key, x => (byte[])x.Value) ?? new Dictionary<ushort, byte[]>(),
            props.ServiceData?.ToDictionary(x => x.Key, x => (byte[])x.Value) ?? new Dictionary<string, byte[]>(),
            timestamp
        );
    }

    public void Dispose()
    {
        List<Watch> toDispose;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            toDispose = _watchers.Values.ToList();
            _watchers.Clear();
        }

        foreach (var watch in toDispose)
        {
            Release(watch);
        }
    }

    private static void Release(Watch watch)
    {
        SafeDispose(watch.Subscription);
        SafeDispose(watch.Device);
    }

    private static void SafeDispose(IDisposable watcher)
    {
        try { watcher.Dispose(); }
        catch { }
    }
}
