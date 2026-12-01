using Microsoft.Extensions.Options;
using Linux.Bluetooth;
using Tmds.DBus;

namespace Reeve.Adapters.Bluetooth;

public class BlueZAdapterClient : IBluetoothAdapterClient, IDisposable
{
    private readonly ILogger<BlueZAdapterClient> _logger;
    private readonly BluetoothAdapterOptions _options;
    private readonly Lock _gate = new();
    private ScanSession? _session;

    private static readonly TimeSpan TrackerSweepInterval = TimeSpan.FromMinutes(1);
    private const string BlueZService = "org.bluez";

    public event EventHandler<BleSighting>? AdvertisementReceived;

    public event EventHandler<string>? ScanLost;

    public BlueZAdapterClient(ILogger<BlueZAdapterClient> logger, IOptions<BluetoothAdapterOptions> options)
    {
        _logger = logger;
        _options = options.Value;
    }

    public async Task StartDiscoveryAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _session) != null) return;

        ScanSession? session = null;
        try
        {
            var adapter = await ResolveAdapterAsync();
            session = new ScanSession(adapter, new BleAdvertisementTracker(
                _options.MinRssiDbm,
                adv => AdvertisementReceived?.Invoke(this, adv)));
            lock (_gate) _session = session;

            var armed = session;
            session.Track(await Connection.System.ResolveServiceOwnerAsync(
                BlueZService, change => OnBlueZOwnerChanged(armed, change)));
            session.Track(await adapter.WatchPropertiesAsync(changes => OnAdapterPropertiesChanged(armed, changes)));
            await WatchRemovalsAsync(session);

            // Only a radio that is off is powered on: on a host's bluetoothd the adapter may not set properties, and
            // the host powers its radio itself.
            if (!await adapter.GetPoweredAsync())
            {
                await adapter.SetPoweredAsync(true);
            }

            await adapter.SetDiscoveryFilterAsync(new Dictionary<string, object>
            {
                ["Transport"] = "le",
                ["DuplicateData"] = true
            });

            session.Track(new Timer(_ => _ = SweepTrackerAsync(armed), null, TrackerSweepInterval, TrackerSweepInterval));

            adapter.DeviceFound += OnDeviceFound;

            await adapter.StartDiscoveryAsync();
            if (session.IsDisposed)
            {
                throw new InvalidOperationException("Bluetooth discovery was lost while it was starting.");
            }

            _logger.LogInformation("Started Bluetooth LE discovery on {Adapter}", adapter.ObjectPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start Bluetooth discovery");
            if (session != null) TearDown(session);
            throw;
        }
    }

    private async Task WatchRemovalsAsync(ScanSession session)
    {
        var objectManager = Connection.System.CreateProxy<IObjectManager>(BlueZService, "/");
        session.Track(await objectManager.WatchInterfacesRemovedAsync(removed => OnInterfacesRemoved(session, removed)));
    }

    private async Task<Adapter> ResolveAdapterAsync()
    {
        if (!ShouldAutoDetectAdapter(_options.AdapterName))
        {
            var configured = _options.AdapterName.Trim();
            var named = await BlueZManager.GetAdapterAsync(configured);
            _logger.LogInformation("Using configured Bluetooth adapter {Adapter}", configured);
            return named;
        }

        var adapters = await BlueZManager.GetAdaptersAsync();
        var chosen = adapters.FirstOrDefault();
        if (chosen == null)
        {
            throw new Exception(
                "No Bluetooth adapter found (auto-detect). Ensure a BLE controller is present and bluetoothd " +
                "is exposing it on D-Bus.");
        }

        foreach (var unused in adapters.Skip(1))
        {
            unused.Dispose();
        }

        if (adapters.Count > 1)
        {
            _logger.LogWarning(
                "Multiple Bluetooth adapters present ({Count}); auto-selected the first ({Adapter}). " +
                "Set Bluetooth__AdapterName to a specific hciN to pin one.", adapters.Count, chosen.ObjectPath);
        }
        else
        {
            _logger.LogInformation("Auto-detected Bluetooth adapter {Adapter}", chosen.ObjectPath);
        }

        return chosen;
    }

    internal static bool ShouldAutoDetectAdapter(string? configuredName)
        => string.IsNullOrWhiteSpace(configuredName)
           || string.Equals(configuredName.Trim(), "auto", StringComparison.OrdinalIgnoreCase);

    private async Task OnDeviceFound(Adapter sender, DeviceFoundEventArgs args)
    {
        var device = new BlueZDeviceAdapter(args.Device, sender);
        var tracker = Volatile.Read(ref _session)?.Tracker;
        if (tracker == null)
        {
            device.Dispose();
            return;
        }

        try
        {
            await tracker.OnDeviceFoundAsync(device);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error processing discovered device");
        }
    }

    private void OnInterfacesRemoved(ScanSession session, (ObjectPath @object, string[] interfaces) removed)
    {
        if (BlueZScanLoss.FromInterfacesRemoved(session.AdapterPath, removed.@object.ToString(), removed.interfaces) is { } loss)
        {
            Lose(session, loss);
            return;
        }

        if (removed.interfaces.Contains(BlueZScanLoss.DeviceInterface))
        {
            session.Tracker.OnDeviceRemoved(removed.@object.ToString());
        }
    }

    private void OnAdapterPropertiesChanged(ScanSession session, PropertyChanges changes)
    {
        if (BlueZScanLoss.FromAdapterProperties(changes) is { } loss)
        {
            Lose(session, loss);
        }
    }

    private void OnBlueZOwnerChanged(ScanSession session, ServiceOwnerChangedEventArgs change)
    {
        if (BlueZScanLoss.FromServiceOwner(change.NewOwner) is { } loss)
        {
            Lose(session, loss);
        }
    }

    private void Lose(ScanSession session, string reason) => _ = Task.Run(() =>
    {
        if (!TearDown(session)) return;
        _logger.LogWarning("Bluetooth LE discovery on {Adapter} was lost: {Reason}", session.AdapterPath, reason);
        ScanLost?.Invoke(this, reason);
    });

    private async Task SweepTrackerAsync(ScanSession session)
    {
        try
        {
            await session.Tracker.SweepAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error sweeping idle BLE device watches");
        }
    }

    private bool TearDown(ScanSession session)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_session, session)) return false;
            _session = null;
        }

        session.Adapter.DeviceFound -= OnDeviceFound;
        session.Dispose();
        return true;
    }

    public async Task StopDiscoveryAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _session) is not { } session) return;

        try
        {
            await session.Adapter.StopDiscoveryAsync();
        }
        finally
        {
            TearDown(session);
        }

        _logger.LogInformation("Stopped Bluetooth discovery");
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _session) is { } session)
        {
            TearDown(session);
        }
    }

    private sealed class ScanSession(Adapter adapter, BleAdvertisementTracker tracker) : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly List<IDisposable> _resources = [];
        private bool _disposed;

        public Adapter Adapter { get; } = adapter;
        public string AdapterPath { get; } = adapter.ObjectPath.ToString();
        public BleAdvertisementTracker Tracker { get; } = tracker;

        public bool IsDisposed
        {
            get
            {
                lock (_gate) return _disposed;
            }
        }

        public void Track(IDisposable resource)
        {
            lock (_gate)
            {
                if (!_disposed)
                {
                    _resources.Add(resource);
                    return;
                }
            }

            resource.Dispose();
        }

        public void Dispose()
        {
            IDisposable[] resources;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                resources = [.. _resources];
                _resources.Clear();
            }

            foreach (var resource in resources)
            {
                resource.Dispose();
            }

            Tracker.Dispose();
            Adapter.Dispose();
        }
    }
}
