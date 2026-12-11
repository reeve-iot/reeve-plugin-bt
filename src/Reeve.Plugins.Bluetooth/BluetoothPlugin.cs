using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Navigation;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginAbstractions.Views;
using Reeve.Adapters.Protocol;

namespace Reeve.Plugins.Bluetooth;

public sealed partial class BluetoothPlugin : IInputPlugin, IInstanceActionFlowProvider, IPluginViewProvider, IPluginNavigationProvider, IAdapterTelemetryIngestor
{
    public const string BleAdapterWorkloadId = "ble-adapter";

    public const string AdapterPublicKeyStateKey = "__adapterPubKey";

    private static readonly TimeSpan AdapterFreshness = TimeSpan.FromMinutes(2);

    internal const string MeterName = "Reeve.Plugins.Bluetooth";

    internal const string AdaptersOnlineGaugeName = "reeve_ble_adapters_online";

    internal const string InstanceIdTag = "instance_id";

    private readonly Guid _instanceId;
    private readonly IPluginHostServices _hostServices;
    private readonly ILogger _logger;

    private readonly ConcurrentDictionary<string, AdapterKeyEntry> _adapterKeyBySource = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, TypedDiscoveredDevice> _deviceRegistry = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, byte> _bindkeySyncInFlight = new(StringComparer.OrdinalIgnoreCase);

    // The adapter keys each device's stored bindkey has been delivered under. Held only for devices whose adapter key
    // is held, so it is bounded with _adapterKeyBySource.
    private readonly ConcurrentDictionary<string, string[]> _bindkeySynced = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, long> _registryHeard = new(StringComparer.OrdinalIgnoreCase);

    private long _registryClock;

    // The names of classified devices the registry dropped, so a device that returns keeps its name. Bounded by
    // clearing it when it fills.
    private readonly ConcurrentDictionary<string, string> _evictedNames = new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _capacityGate = new();

    private IWorkloadCommandSender? _commandSender;

    private Meter? _meter;

    private volatile bool _started;

    public BluetoothPlugin(Guid instanceId, IPluginHostServices hostServices)
    {
        _instanceId = instanceId;
        _hostServices = hostServices;
        _logger = hostServices.Logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_started) return Task.CompletedTask;
        _started = true;

        _meter = new Meter(new MeterOptions(MeterName) { Scope = this });
        _meter.CreateObservableGauge(
            AdaptersOnlineGaugeName,
            () => new Measurement<int>(OnlineAdapterCount(),
                new KeyValuePair<string, object?>(InstanceIdTag, _instanceId.ToString())),
            description: "Number of online Bluetooth adapter instances (distinct adapter keys seen on the session state feed)");

        _commandSender = _hostServices.TryGet<IWorkloadCommandSender>();

        if (_commandSender is null)
        {
            _logger.LogWarning("Bluetooth plugin: IWorkloadCommandSender not available (missing '{Perm}' grant); " +
                               "bindkey provisioning cannot reach the adapter.", PluginPermissions.WorkloadsCommand);
        }

        return Task.CompletedTask;
    }

    private string? ApplyDeviceState(string sourceId, string? stateJson, DateTimeOffset learnedAtUtc)
    {
        if (string.IsNullOrEmpty(stateJson))
            return null;

        using var doc = JsonDocument.Parse(stateJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return null;

        if (!doc.RootElement.TryGetProperty(AdapterPublicKeyStateKey, out var pkEl) ||
            pkEl.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var pubKey = pkEl.GetString();
        if (string.IsNullOrEmpty(pubKey))
            return null;

        MakeRoomForAdapterKey(sourceId);

        _adapterKeyBySource.AddOrUpdate(sourceId, new AdapterKeyEntry(pubKey, learnedAtUtc),
            (_, held) => learnedAtUtc >= held.LastSeenUtc
                ? new AdapterKeyEntry(pubKey, learnedAtUtc)
                : held);

        if (IsBleAddress(sourceId) && !_deviceRegistry.ContainsKey(sourceId) && MakeRoomInRegistry(sourceId))
        {
            var name = _evictedNames.TryRemove(sourceId, out var held) ? held : sourceId;
            _deviceRegistry.TryAdd(sourceId, new DiscoveredUnknownDevice(sourceId, name, null));
        }
        return pubKey;
    }

    private Task LearnAdapterKeyAsync(string sourceId, string stateJson, DateTimeOffset receivedAtUtc, CancellationToken ct)
    {
        try
        {
            if (ApplyDeviceState(sourceId, stateJson, receivedAtUtc) is not { } pubKey)
                return Task.CompletedTask;

            return SyncBindkeyAsync(sourceId, pubKey, ct);
        }
        catch (JsonException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Bluetooth plugin: error reading the adapter key of a device-state frame");
        }

        return Task.CompletedTask;
    }

    private async Task SyncBindkeyAsync(string sourceId, string adapterPubKeyHex, CancellationToken ct)
    {
        if (_commandSender is null || IsBindkeySynced(sourceId, adapterPubKeyHex))
            return;

        var storage = _hostServices.TryGet<IObjectStorageAccess>()?.Storage;
        if (storage is null)
            return;

        if (!_bindkeySyncInFlight.TryAdd(sourceId, 0))
            return;

        try
        {
            var keyBytes = await storage.GetBytesAsync(BindkeyStorageKey(sourceId), ct).ConfigureAwait(false);
            if (keyBytes is { Length: > 0 })
            {
                var dispatch = await DispatchSealedBindkeyAsync(sourceId, Encoding.UTF8.GetString(keyBytes), adapterPubKeyHex, ct);
                if (!dispatch.Applied)
                    return;

                _logger.LogInformation("Bluetooth plugin: stored bindkey sealed to the device's current adapter key and delivered");
            }

            MarkBindkeySynced(sourceId, adapterPubKeyHex);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Bluetooth plugin: delivering a stored bindkey failed; will retry on a later frame");
        }
        finally
        {
            _bindkeySyncInFlight.TryRemove(sourceId, out _);
        }
    }

    private const int MaxSyncedAdapterKeysPerDevice = 8;

    private bool IsBindkeySynced(string sourceId, string adapterPubKeyHex) =>
        _bindkeySynced.TryGetValue(sourceId, out var keys)
        && keys.Contains(adapterPubKeyHex, StringComparer.OrdinalIgnoreCase);

    private void MarkBindkeySynced(string sourceId, string adapterPubKeyHex)
    {
        if (IsBindkeySynced(sourceId, adapterPubKeyHex))
            return;

        var liveKeys = _adapterKeyBySource.Values
            .Select(e => e.PublicKeyHex)
            .Append(adapterPubKeyHex)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _bindkeySynced.AddOrUpdate(sourceId, [adapterPubKeyHex],
            (_, held) => held.Where(liveKeys.Contains)
                .Append(adapterPubKeyHex)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .TakeLast(MaxSyncedAdapterKeysPerDevice)
                .ToArray());

        if (_bindkeySynced.Count > MaxTrackedDevices)
        {
            foreach (var held in _bindkeySynced.Keys)
            {
                if (!_adapterKeyBySource.ContainsKey(held))
                    _bindkeySynced.TryRemove(held, out _);
            }
        }
    }

    private void ForgetBindkeySynced(string sourceId, string adapterPubKeyHex) =>
        _bindkeySynced.AddOrUpdate(sourceId, [],
            (_, held) => held.Where(k => !string.Equals(k, adapterPubKeyHex, StringComparison.OrdinalIgnoreCase)).ToArray());

    private async Task<BluetoothBindkeyDispatchResult> DispatchSealedBindkeyAsync(
        string deviceId, string bindkeyHex, string adapterPubKeyHex, CancellationToken ct)
    {
        var ciphertext = new AdapterSecretEncryptor().Encrypt(bindkeyHex, adapterPubKeyHex);
        var command = new AdapterCommand("configure", Guid.NewGuid(),
            PayloadJson: JsonSerializer.Serialize(new BluetoothConfigureCommandPayload(deviceId, ciphertext), BluetoothJson.ConfigureCommand));
        return ToDispatchResult(await SendAsync(command, ct));
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _meter?.Dispose();
        _meter = null;

        _started = false;
        return Task.CompletedTask;
    }

    public async Task<BluetoothBindkeyDispatchResult> NotifyBindkeyUpdatedAsync(string deviceId, string bindkeyHex, CancellationToken ct)
    {
        if (_commandSender is null)
            return new BluetoothBindkeyDispatchResult(BluetoothBindkeyDispatchOutcome.NoCommandChannel, 0, 0, 0);

        if (!_adapterKeyBySource.TryGetValue(deviceId, out var keyEntry))
        {
            _logger.LogInformation("Bluetooth plugin: adapter public key for device not yet known — bindkey " +
                                   "persisted, configure deferred until the device is seen on the session feed");
            return new BluetoothBindkeyDispatchResult(BluetoothBindkeyDispatchOutcome.AdapterKeyUnknown, 0, 0, 0);
        }

        var result = await DispatchSealedBindkeyAsync(deviceId, bindkeyHex, keyEntry.PublicKeyHex, ct);
        if (result.Applied)
            MarkBindkeySynced(deviceId, keyEntry.PublicKeyHex);
        else
            ForgetBindkeySynced(deviceId, keyEntry.PublicKeyHex);
        return result;
    }

    public async Task<BluetoothBindkeyDispatchResult> NotifyBindkeyRemovedAsync(string deviceId, CancellationToken ct)
    {
        if (_commandSender is null)
            return new BluetoothBindkeyDispatchResult(BluetoothBindkeyDispatchOutcome.NoCommandChannel, 0, 0, 0);

        var command = new AdapterCommand("configure", Guid.NewGuid(),
            PayloadJson: JsonSerializer.Serialize(new BluetoothConfigureCommandPayload(deviceId, null), BluetoothJson.ConfigureCommand));

        return ToDispatchResult(await SendAsync(command, ct));
    }

    private async Task<WorkloadCommandDispatch> SendAsync(AdapterCommand command, CancellationToken ct)
    {
        try
        {
            return await _commandSender!.SendAdapterCommandAsync(BleAdapterWorkloadId, command, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Bluetooth plugin: dispatching '{Kind}' command to the BLE adapter failed", command.CommandKind);
            return new WorkloadCommandDispatch(WorkloadCommandDispatchOutcome.SendFailed, 0, 0, 0);
        }
    }

    private static BluetoothBindkeyDispatchResult ToDispatchResult(WorkloadCommandDispatch dispatch)
    {
        var outcome = dispatch.Outcome switch
        {
            WorkloadCommandDispatchOutcome.Delivered => BluetoothBindkeyDispatchOutcome.Delivered,
            WorkloadCommandDispatchOutcome.PartialDelivered => BluetoothBindkeyDispatchOutcome.PartiallyDelivered,
            WorkloadCommandDispatchOutcome.NoTarget => BluetoothBindkeyDispatchOutcome.NoAdapterOnline,
            WorkloadCommandDispatchOutcome.NoSession => BluetoothBindkeyDispatchOutcome.NoAdapterOnline,
            WorkloadCommandDispatchOutcome.SendFailed => BluetoothBindkeyDispatchOutcome.SendFailed,
            _ => BluetoothBindkeyDispatchOutcome.SendFailed,
        };
        return new BluetoothBindkeyDispatchResult(outcome, dispatch.Matched, dispatch.Delivered, dispatch.Failed);
    }

    internal int OnlineAdapterCount()
    {
        var cutoff = DateTimeOffset.UtcNow - AdapterFreshness;
        return _adapterKeyBySource.Values
            .Where(e => e.LastSeenUtc >= cutoff)
            .Select(e => e.PublicKeyHex)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
    }

    public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            $"Bluetooth devices are read-only BLE sensors: '{commandName}' for {deviceSourceId} cannot be sent to the device.");

    public PluginHealthReport GetHealth()
    {
        var now = DateTimeOffset.UtcNow;
        if (_commandSender is null)
        {
            return new PluginHealthReport(PluginHealthStatus.Degraded,
                "No workload-command channel — bindkey provisioning cannot reach the BLE adapter.", now);
        }

        if (DegradedRadio() is { } radio)
        {
            return new PluginHealthReport(PluginHealthStatus.Degraded,
                $"BLE adapter {radio.InstanceId} is not scanning: {radio.LastError?.TrimEnd('.') ?? radio.Status}.", now);
        }

        var online = OnlineAdapterCount();
        return online > 0
            ? new PluginHealthReport(PluginHealthStatus.Healthy, $"{online} BLE adapter(s) online.", now)
            : new PluginHealthReport(PluginHealthStatus.Healthy,
                "Ready; no BLE adapter has reported over the session yet.", now);
    }

    [GeneratedRegex("[^A-Za-z0-9._-]", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex StorageSegmentRegex();

    private static string StorageSegment(string deviceId) =>
        StorageSegmentRegex().Replace(deviceId ?? string.Empty, "_");

    private static string BindkeyStorageKey(string deviceId) => $"bindkey/{StorageSegment(deviceId)}";

    private IObjectStorage RequireStorage() =>
        (_hostServices.TryGet<IObjectStorageAccess>()
            ?? throw new InvalidOperationException("Bluetooth plugin requires the 'storage' capability.")).Storage;

    public async Task PersistBindkeyAsync(string deviceId, string bindkeyHex, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(bindkeyHex);
        await RequireStorage()
            .PutBytesAsync(BindkeyStorageKey(deviceId), bytes, new PutOptions(Sensitive: true), ct)
            .ConfigureAwait(false);
    }

    public async Task DeletePersistedBindkeyAsync(string deviceId, CancellationToken ct)
    {
        await RequireStorage().DeleteAsync(BindkeyStorageKey(deviceId), ct).ConfigureAwait(false);
    }

    internal IReadOnlyDictionary<string, TypedDiscoveredDevice> DiscoveredDevices => _deviceRegistry;

    internal int TrackedAdapterKeyCount => _adapterKeyBySource.Count;

    internal int TrackedBindkeySyncCount => _bindkeySynced.Count;

    internal int TrackedRegistryHeardCount => _registryHeard.Count;

    // Every BLE device in radio range reaches these maps, and a transmitter can claim a new static random address
    // for every advertisement, so the maps are bounded: unbounded, they would grow the host process without limit.
    internal const int MaxTrackedDevices = 2048;

    [GeneratedRegex(@"^([0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}\z", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BleAddressRegex();

    internal static bool IsBleAddress(string? value) => value is not null && BleAddressRegex().IsMatch(value);

    // Marks a device as just heard and, when the registry is full and the device is new to it, evicts the devices
    // heard least recently until there is room. A real sensor advertises every few seconds, so it stays; a
    // transmitter cycling through addresses only displaces its own earlier addresses. Eviction is serialised, so
    // concurrent frames overshoot the bound by at most the number of callers at that moment, never cumulatively.
    private bool MakeRoomInRegistry(string sourceId)
    {
        _registryHeard[sourceId] = Interlocked.Increment(ref _registryClock);
        if (_deviceRegistry.ContainsKey(sourceId) || _deviceRegistry.Count < MaxTrackedDevices)
            return true;

        lock (_capacityGate)
        {
            EvictLeastRecentlyHeard(sourceId);
            ForgetHeardTimesOfAbsentDevices();
        }

        return true;
    }

    private void EvictLeastRecentlyHeard(string sourceId)
    {
        while (_deviceRegistry.Count >= MaxTrackedDevices)
        {
            if (FindLeastRecentlyHeard(sourceId) is not { } victim)
                break;

            if (!_deviceRegistry.TryRemove(victim))
                continue;

            _registryHeard.TryRemove(victim.Key, out _);
            RememberEvictedName(victim);
        }
    }

    private KeyValuePair<string, TypedDiscoveredDevice>? FindLeastRecentlyHeard(string sourceId)
    {
        KeyValuePair<string, TypedDiscoveredDevice>? oldest = null;
        var oldestHeard = long.MaxValue;
        foreach (var entry in _deviceRegistry)
        {
            if (string.Equals(entry.Key, sourceId, StringComparison.OrdinalIgnoreCase))
                continue;

            var heard = _registryHeard.TryGetValue(entry.Key, out var h) ? h : 0;
            if (heard < oldestHeard)
            {
                oldest = entry;
                oldestHeard = heard;
            }
        }

        return oldest;
    }

    private void RememberEvictedName(KeyValuePair<string, TypedDiscoveredDevice> victim)
    {
        if (victim.Value is DiscoveredUnknownDevice
            || string.Equals(victim.Value.FriendlyName, victim.Key, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_evictedNames.Count >= MaxTrackedDevices) _evictedNames.Clear();
        _evictedNames[victim.Key] = victim.Value.FriendlyName;
    }

    private void ForgetHeardTimesOfAbsentDevices()
    {
        if (_registryHeard.Count <= 2 * MaxTrackedDevices)
            return;

        foreach (var key in _registryHeard.Keys)
        {
            if (!_deviceRegistry.ContainsKey(key)) _registryHeard.TryRemove(key, out _);
        }
    }

    private void MakeRoomForAdapterKey(string sourceId)
    {
        if (_adapterKeyBySource.ContainsKey(sourceId) || _adapterKeyBySource.Count < MaxTrackedDevices)
            return;

        lock (_capacityGate)
        {
            while (_adapterKeyBySource.Count >= MaxTrackedDevices)
            {
                KeyValuePair<string, AdapterKeyEntry>? oldest = null;
                foreach (var entry in _adapterKeyBySource)
                {
                    if (oldest is null || entry.Value.LastSeenUtc < oldest.Value.Value.LastSeenUtc)
                        oldest = entry;
                }

                if (oldest is not { } victim)
                    break;

                if (_adapterKeyBySource.TryRemove(victim))
                    _bindkeySynced.TryRemove(victim.Key, out _);
            }
        }
    }

    private const string BindkeysViewId = "bindkeys";

    public IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows =>
        [
            new BluetoothSetBindkeyActionFlow(this),
            new BluetoothRemoveBindkeyActionFlow(this),
        ];

    public IReadOnlyCollection<PluginViewDescriptor> Views =>
        [new PluginViewDescriptor(BindkeysViewId, "Bluetooth")];

    public IReadOnlyCollection<PluginNavEntryDescriptor> NavigationEntries =>
        [new PluginNavEntryDescriptor("Bluetooth", BindkeysViewId, null)];

    public async Task<PluginViewContent?> BuildViewAsync(string viewId, CancellationToken ct)
    {
        if (!string.Equals(viewId, BindkeysViewId, StringComparison.Ordinal))
            return null;

        var storage = _hostServices.TryGet<IObjectStorageAccess>()?.Storage;

        var sb = new StringBuilder();
        sb.AppendLine("# Bluetooth bindkeys");
        sb.AppendLine();
        sb.AppendLine("Encrypted BLE sensors (e.g. Xiaomi LYWSD03MMC) need a per-device bindkey before their " +
                      "readings can be decoded. Use the **Set device bindkey** action to provision one.");
        sb.AppendLine();

        var devices = _deviceRegistry.ToArray();
        if (devices.Length == 0)
        {
            sb.AppendLine("_No BLE devices discovered yet. Battery sensors must be advertising to appear here._");
            return new PluginViewContent("Markdown", sb.ToString());
        }

        sb.AppendLine("| Device | MAC | Bindkey |");
        sb.AppendLine("| --- | --- | --- |");
        foreach (var (externalId, device) in devices.OrderBy(d => d.Value.FriendlyName, StringComparer.OrdinalIgnoreCase))
        {
            var hasKey = storage is not null
                && await storage.ExistsAsync(BindkeyStorageKey(externalId), ct).ConfigureAwait(false);
            var name = BluetoothDisplayText.Markdown(device.FriendlyName) is { Length: > 0 } shown ? shown : "_unnamed_";
            sb.AppendLine($"| {name} | {BluetoothDisplayText.MarkdownCode(externalId)} | {(hasKey ? "✅ set" : "— not set")} |");
        }

        return new PluginViewContent("Markdown", sb.ToString());
    }

    public ValueTask DisposeAsync()
    {
        return new ValueTask(StopAsync(CancellationToken.None));
    }

    internal readonly record struct AdapterKeyEntry(string PublicKeyHex, DateTimeOffset LastSeenUtc);
}
