using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Bluetooth;

public sealed partial class BluetoothPlugin : IAdapterObservationConsumer, IAdapterObservationCheckpointSource
{
    private const int ObservationCheckpointSchemaVersion = 1;

    private readonly object _observationGate = new();
    private bool _observationIncomplete;
    private int _observationIncompleteEpoch;

    public IReadOnlySet<string> ObservedDataKinds { get; } = new[] { RadioHealthDataKind }.ToFrozenSet(StringComparer.Ordinal);

    public ObservedTelemetry ObservedTelemetry =>
        ObservedTelemetry.State | ObservedTelemetry.Discovered | ObservedTelemetry.Snapshot;

    public ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(observation);
        switch (observation.FrameKind)
        {
            case SessionDataKinds.State:
                ObserveState(Bind(observation.PayloadJson, ObservationJson.DeviceStateMessage), observation.ReceivedAtUtc);
                break;
            case SessionDataKinds.Discovered:
                ApplyDiscovered(Bind(observation.PayloadJson, ObservationJson.DiscoveredDeviceMessage));
                break;
            case ObservedSnapshotKind:
                ObserveSnapshot(Bind(observation.PayloadJson, ObservationJson.SnapshotPayload), observation.ReceivedAtUtc);
                break;
            case RadioHealthDataKind:
                ApplyRadioHealth(observation.PayloadJson);
                break;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(gap);
        MarkObservationIncomplete();
        _logger.LogWarning("Bluetooth plugin: observations of workload instance {InstanceId} may be missing ({Reason}); " +
                           "this replica claims no complete view until it is given one", gap.Instance.InstanceId, gap.Reason);
        return ValueTask.CompletedTask;
    }

    public ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct)
    {
        bool incomplete;
        lock (_observationGate) incomplete = _observationIncomplete;

        var state = new BluetoothObservationCheckpoint
        {
            SchemaVersion = ObservationCheckpointSchemaVersion,
            Adapters = _adapterKeyBySource.ToDictionary(e => e.Key, e => e.Value, StringComparer.OrdinalIgnoreCase),
            Devices = _deviceRegistry.ToDictionary(e => e.Key, e => e.Value, StringComparer.OrdinalIgnoreCase),
        };

        if (state.Adapters.Count == 0 && state.Devices.Count == 0)
            return ValueTask.FromResult<AdapterObservationCheckpoint?>(null);

        var json = JsonSerializer.Serialize(state, ObservationJson.BluetoothObservationCheckpoint);
        return ValueTask.FromResult<AdapterObservationCheckpoint?>(new AdapterObservationCheckpoint(json, !incomplete));
    }

    public ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct)
    {
        var state = JsonSerializer.Deserialize(checkpointJson, ObservationJson.BluetoothObservationCheckpoint)
                    ?? throw new JsonException("The observation checkpoint was empty.");
        if (state.SchemaVersion != ObservationCheckpointSchemaVersion)
            throw new JsonException($"Unsupported observation checkpoint schema {state.SchemaVersion}.");

        int epoch;
        lock (_observationGate)
        {
            _observationIncomplete = true;
            epoch = _observationIncompleteEpoch;
        }

        // A checkpoint written before the maps were bounded can hold any number of entries, including the adapter's
        // hashed discovery candidates: restore within the bounds the live maps keep.
        Replace(_adapterKeyBySource, state.Adapters
            .OrderByDescending(e => e.Value.LastSeenUtc)
            .Take(MaxTrackedDevices)
            .ToDictionary(e => e.Key, e => e.Value, StringComparer.OrdinalIgnoreCase));
        Replace(_deviceRegistry, state.Devices
            .Where(e => e.Value is not DiscoveredUnknownDevice || IsBleAddress(e.Key))
            .OrderBy(e => e.Value is DiscoveredUnknownDevice ? 1 : 0)
            .Take(MaxTrackedDevices)
            .ToDictionary(e => e.Key, e => e.Value, StringComparer.OrdinalIgnoreCase));
        _registryHeard.Clear();
        foreach (var key in _bindkeySynced.Keys)
        {
            if (!_adapterKeyBySource.ContainsKey(key)) _bindkeySynced.TryRemove(key, out _);
        }

        lock (_observationGate)
            if (_observationIncompleteEpoch == epoch) _observationIncomplete = false;

        return ValueTask.CompletedTask;
    }

    private void ObserveState(DeviceStateMessage message, DateTimeOffset receivedAtUtc)
    {
        var stateJson = JsonSerializer.Serialize(message.Telemetry, BluetoothJson.Telemetry);
        ApplyDeviceState(message.ExternalId, stateJson, receivedAtUtc);
        ApplyStateUpgrade(message.ExternalId, stateJson);
    }

    private void ObserveSnapshot(SnapshotPayload snapshot, DateTimeOffset receivedAtUtc)
    {
        foreach (var device in snapshot.Devices) ApplyDiscovered(device);
        foreach (var state in snapshot.States) ObserveState(state, receivedAtUtc);
    }

    private void MarkObservationIncomplete()
    {
        lock (_observationGate)
        {
            _observationIncomplete = true;
            _observationIncompleteEpoch++;
        }
    }

    private static T Bind<T>(string payloadJson, JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.Deserialize(payloadJson, typeInfo)
        ?? throw new JsonException($"An observed frame carried no {typeof(T).Name}.");

    private static void Replace<T>(System.Collections.Concurrent.ConcurrentDictionary<string, T> target,
        Dictionary<string, T> source)
    {
        target.Clear();
        foreach (var (key, value) in source) target[key] = value;
    }

    private const string ObservedSnapshotKind = "snapshot";

    private static BluetoothObservationJsonContext ObservationJson => BluetoothObservationJsonContext.Default;
}

internal sealed class BluetoothObservationCheckpoint
{
    public int SchemaVersion { get; set; }
    public Dictionary<string, BluetoothPlugin.AdapterKeyEntry> Adapters { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, TypedDiscoveredDevice> Devices { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
