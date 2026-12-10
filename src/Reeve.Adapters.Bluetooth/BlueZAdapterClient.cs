using Microsoft.Extensions.Options;
using Reeve.Adapters.Bluetooth.BlueZ;
using Tmds.DBus.Protocol;

namespace Reeve.Adapters.Bluetooth;

public sealed class BlueZAdapterClient : IBluetoothAdapterClient, IDisposable
{
    private readonly ILogger<BlueZAdapterClient> _logger;
    private readonly BluetoothAdapterOptions _options;
    private readonly Lock _gate = new();
    private ScanSession? _session;

    private static readonly TimeSpan TrackerSweepInterval = TimeSpan.FromMinutes(1);
    private const string BlueZService = "org.bluez";
    private const string AdapterPathPrefix = "/org/bluez/";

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
        DBusConnection? connection = null;
        try
        {
            connection = new DBusConnection(DBusAddress.System
                ?? throw new InvalidOperationException("The D-Bus system bus address is not known."));
            await connection.ConnectAsync();
            var objectManager = new ObjectManager(connection, BlueZService, "/");
            var adapter = await ResolveAdapterAsync(connection, objectManager);
            session = new ScanSession(connection, adapter, new BleAdvertisementTracker(
                _options.MinRssiDbm,
                adv => AdvertisementReceived?.Invoke(this, adv)));
            connection = null;
            lock (_gate) _session = session;

            var armed = session;
            _ = WatchDisconnectAsync(armed);
            session.Track(await WatchBlueZOwnerAsync(armed));
            session.Track(await adapter.WatchPropertiesChangedAsync(
                changes => OnAdapterPropertiesChanged(armed, BlueZConvert.ToChanges(changes)), emitOnCapturedContext: false));
            session.Track(await objectManager.WatchInterfacesRemovedAsync(
                removed => OnInterfacesRemoved(armed, removed.Object.ToString(), removed.Interfaces), emitOnCapturedContext: false));
            session.Track(await objectManager.WatchInterfacesAddedAsync(
                added => OnInterfacesAdded(armed, added.Object.ToString(), added.Interfaces), emitOnCapturedContext: false));

            if (!await adapter.GetPoweredAsync())
            {
                await adapter.SetPoweredAsync(true);
            }

            await adapter.SetDiscoveryFilterAsync(new Dictionary<string, VariantValue>
            {
                ["Transport"] = "le",
                ["DuplicateData"] = true
            });

            session.Track(new Timer(state => _ = SweepTrackerAsync(armed), null, TrackerSweepInterval, TrackerSweepInterval));

            await ReportKnownDevicesAsync(armed, objectManager);

            await adapter.StartDiscoveryAsync();
            if (session.IsDisposed)
            {
                throw new InvalidOperationException("Bluetooth discovery was lost while it was starting.");
            }

            _logger.LogInformation("Started Bluetooth LE discovery on {Adapter}", session.AdapterPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start Bluetooth discovery");
            connection?.Dispose();
            if (session != null) TearDown(session);
            throw;
        }
    }

    private async Task<Adapter1> ResolveAdapterAsync(DBusConnection connection, ObjectManager objectManager)
    {
        var objects = await objectManager.GetManagedObjectsAsync();
        var adapters = objects
            .Where(o => o.Value.ContainsKey(BlueZScanLoss.AdapterInterface))
            .Select(o => o.Key.ToString())
            .ToList();

        if (!ShouldAutoDetectAdapter(_options.AdapterName))
        {
            var configured = _options.AdapterName.Trim();
            var path = AdapterPathPrefix + configured;
            if (!adapters.Contains(path, StringComparer.Ordinal))
            {
                throw new InvalidOperationException($"Bluetooth adapter {configured} not found.");
            }

            _logger.LogInformation("Using configured Bluetooth adapter {Adapter}", configured);
            return new Adapter1(connection, BlueZService, path);
        }

        if (adapters.Count == 0)
        {
            throw new InvalidOperationException(
                "No Bluetooth adapter found (auto-detect). Ensure a BLE controller is present and bluetoothd " +
                "is exposing it on D-Bus.");
        }

        var chosen = adapters[0];
        if (adapters.Count > 1)
        {
            _logger.LogWarning(
                "Multiple Bluetooth adapters present ({Count}); auto-selected the first ({Adapter}). " +
                "Set Bluetooth__AdapterName to a specific hciN to pin one.", adapters.Count, chosen);
        }
        else
        {
            _logger.LogInformation("Auto-detected Bluetooth adapter {Adapter}", chosen);
        }

        return new Adapter1(connection, BlueZService, chosen);
    }

    private async Task<IDisposable> WatchBlueZOwnerAsync(ScanSession session)
    {
        var rule = new MatchRule
        {
            Type = MessageType.Signal,
            Sender = "org.freedesktop.DBus",
            Path = "/org/freedesktop/DBus",
            Interface = "org.freedesktop.DBus",
            Member = "NameOwnerChanged",
            Arg0 = BlueZService,
        };

        return await session.Connection.AddMatchAsync(
            rule,
            static (Message message, object? _) =>
            {
                var reader = message.GetBodyReader();
                reader.ReadString();
                reader.ReadString();
                return reader.ReadString();
            },
            (Notification<string> notification) =>
            {
                if (notification.HasValue && BlueZScanLoss.FromServiceOwner(notification.Value) is { } loss)
                {
                    Lose(session, loss);
                }
            },
            emitOnCapturedContext: false);
    }

    private async Task WatchDisconnectAsync(ScanSession session)
    {
        var reason = await session.Connection.DisconnectedAsync().ConfigureAwait(false);
        Lose(session, reason is null ? "the D-Bus connection was closed" : $"the D-Bus connection was lost: {reason.Message}");
    }

    private async Task ReportKnownDevicesAsync(ScanSession session, ObjectManager objectManager)
    {
        var objects = await objectManager.GetManagedObjectsAsync();
        foreach (var (path, interfaces) in objects)
        {
            OnInterfacesAdded(session, path.ToString(), interfaces);
        }
    }

    private void OnInterfacesAdded(ScanSession session, string path, Dictionary<string, Dictionary<string, VariantValue>> interfaces)
    {
        if (!interfaces.ContainsKey(BlueZScanLoss.DeviceInterface)
            || !path.StartsWith(session.AdapterPath + "/", StringComparison.Ordinal))
        {
            return;
        }

        var device = new BlueZDeviceAdapter(new Device1(session.Connection, BlueZService, path), session.Adapter);
        _ = OnDeviceFoundAsync(session, device);
    }

    internal static bool ShouldAutoDetectAdapter(string? configuredName)
        => string.IsNullOrWhiteSpace(configuredName)
           || string.Equals(configuredName.Trim(), "auto", StringComparison.OrdinalIgnoreCase);

    private async Task OnDeviceFoundAsync(ScanSession session, BlueZDeviceAdapter device)
    {
        if (session.IsDisposed)
        {
            device.Dispose();
            return;
        }

        try
        {
            await session.Tracker.OnDeviceFoundAsync(device);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error processing discovered device");
        }
    }

    private void OnInterfacesRemoved(ScanSession session, string removedPath, string[] interfaces)
    {
        if (BlueZScanLoss.FromInterfacesRemoved(session.AdapterPath, removedPath, interfaces) is { } loss)
        {
            Lose(session, loss);
            return;
        }

        if (interfaces.Contains(BlueZScanLoss.DeviceInterface))
        {
            session.Tracker.OnDeviceRemoved(removedPath);
        }
    }

    private void OnAdapterPropertiesChanged(ScanSession session, BlePropertyChanges changes)
    {
        if (BlueZScanLoss.FromAdapterProperties(changes) is { } loss)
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

    private sealed class ScanSession(DBusConnection connection, Adapter1 adapter, BleAdvertisementTracker tracker) : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly List<IDisposable> _resources = [];
        private bool _disposed;

        public DBusConnection Connection { get; } = connection;
        public Adapter1 Adapter { get; } = adapter;
        public string AdapterPath { get; } = adapter.Path.ToString();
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
            Connection.Dispose();
        }
    }
}
