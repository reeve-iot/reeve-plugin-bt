using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Bluetooth;

public sealed partial class BluetoothPlugin
{
    public const string BleDiscoveryMetadataKey = "__bleDiscovery";

    public async Task IngestDeviceStateAsync(DeviceStateMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        var stateJson = JsonSerializer.Serialize(message.Telemetry, BluetoothJson.Telemetry);

        await LearnAdapterKeyAsync(message.ExternalId, stateJson, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);

        await ProcessDeviceStateAsync(message.ExternalId, stateJson, cancellationToken).ConfigureAwait(false);
    }

    public async Task IngestDiscoveredDeviceAsync(DiscoveredDeviceMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        var discovered = ApplyDiscovered(message);

        if (discovered is DiscoveredUnknownDevice)
        {
            return;
        }

        await _hostServices.DeviceEvents.DeviceDiscoveredAsync(discovered, cancellationToken).ConfigureAwait(false);
    }

    private TypedDiscoveredDevice ApplyDiscovered(DiscoveredDeviceMessage message)
    {
        var discovered = BuildDiscoveredDevice(message);

        // An unclassified device is held only so that the bindkey actions can list it, and they take a MAC address.
        // Anything else (the adapter's hashed discovery candidates) is not held, and nothing is held past the cap.
        var unknown = discovered is DiscoveredUnknownDevice;
        if ((unknown && !IsBleAddress(discovered.SourceId)) || !MakeRoomInRegistry(discovered.SourceId))
            return discovered;

        var applied = _deviceRegistry.AddOrUpdate(discovered.SourceId, discovered,
            (_, held) => discovered switch
            {
                DiscoveredUnknownDevice when held is not DiscoveredUnknownDevice => held,
                DiscoveredSensorDevice sensor => KeepAnnouncedSlots(sensor, held),
                _ => discovered,
            });

        return discovered is DiscoveredUnknownDevice ? discovered : applied;
    }

    private static DiscoveredSensorDevice KeepAnnouncedSlots(DiscoveredSensorDevice device, TypedDiscoveredDevice held) =>
        held is DiscoveredSensorDevice earlier
            ? device with
            {
                Temperature = device.Temperature ?? earlier.Temperature,
                Humidity = device.Humidity ?? earlier.Humidity,
                Illuminance = device.Illuminance ?? earlier.Illuminance,
                BatteryLevel = device.BatteryLevel ?? earlier.BatteryLevel,
            }
            : device;

    private async Task ProcessDeviceStateAsync(string externalId, string stateJson, CancellationToken ct)
    {
        await TryUpgradeUnknownDeviceFromStateAsync(externalId, stateJson, ct).ConfigureAwait(false);

        _deviceRegistry.TryGetValue(externalId, out var discovered);
        if (discovered is DiscoveredUnknownDevice)
        {
            return;
        }

        if (ReportsOffline(stateJson))
        {
            await _hostServices.DeviceEvents.DeviceAvailabilityChangedAsync(externalId, false, ct).ConfigureAwait(false);
            return;
        }

        if (discovered is null)
        {
            await _hostServices.DeviceEvents.DeviceStateChangedAsync(externalId, stateJson, ct).ConfigureAwait(false);
            return;
        }

        var canonical = BluetoothStateParser.Parse(
            discovered,
            id: Guid.Empty,
            sourceId: externalId,
            friendlyName: discovered.FriendlyName,
            rawPayload: stateJson,
            online: true,
            lastUpdateUtc: null);

        if (canonical is not null)
        {
            await _hostServices.DeviceEvents.DeviceStateChangedAsync(externalId, canonical, stateJson, ct).ConfigureAwait(false);
            return;
        }

        await _hostServices.DeviceEvents.DeviceStateChangedAsync(externalId, stateJson, ct).ConfigureAwait(false);
    }

    private static bool ReportsOffline(string stateJson)
    {
        using var doc = JsonDocument.Parse(stateJson);
        return doc.RootElement.ValueKind == JsonValueKind.Object
            && doc.RootElement.TryGetProperty("online", out var online)
            && online.ValueKind == JsonValueKind.False;
    }

    private static readonly (string StateKey, string Capability)[] SensorStateKeyToCapability =
    {
        ("temperature", "Temperature"),
        ("humidity", "Humidity"),
        ("illuminance", "Illuminance"),
        ("battery", "Battery"),
    };

    private async Task TryUpgradeUnknownDeviceFromStateAsync(string externalId, string stateJson, CancellationToken ct)
    {
        if (ApplyStateUpgrade(externalId, stateJson) is not { } upgraded)
        {
            return;
        }

        await _hostServices.DeviceEvents.DeviceDiscoveredAsync(upgraded, ct).ConfigureAwait(false);
    }

    private TypedDiscoveredDevice? ApplyStateUpgrade(string externalId, string stateJson)
    {
        var existed = _deviceRegistry.TryGetValue(externalId, out var existing);
        if (existed && existing is not DiscoveredUnknownDevice)
        {
            return null;
        }

        var caps = ReadSensorCapabilitiesFromState(stateJson);
        if (caps.Count == 0)
        {
            return null;
        }

        var friendlyName = !string.IsNullOrWhiteSpace(existing?.FriendlyName) ? existing!.FriendlyName
            : _evictedNames.TryRemove(externalId, out var evictedName) ? evictedName
            : externalId;

        var upgraded = ClassifySensor(externalId, friendlyName, caps);
        if (upgraded is null || !MakeRoomInRegistry(externalId))
        {
            return null;
        }

        _deviceRegistry[externalId] = upgraded;
        return upgraded;
    }

    private static IReadOnlyList<string> ReadSensorCapabilitiesFromState(string stateJson)
    {
        if (string.IsNullOrWhiteSpace(stateJson))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var doc = JsonDocument.Parse(stateJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Array.Empty<string>();
            }

            var caps = new List<string>(SensorStateKeyToCapability.Length);
            foreach (var (stateKey, capability) in SensorStateKeyToCapability)
            {
                if (doc.RootElement.TryGetProperty(stateKey, out var v) && v.ValueKind == JsonValueKind.Number)
                {
                    caps.Add(capability);
                }
            }

            return caps;
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private TypedDiscoveredDevice BuildDiscoveredDevice(DiscoveredDeviceMessage message)
    {
        var externalId = message.ExternalId;
        var friendlyName = string.IsNullOrWhiteSpace(message.FriendlyName) ? externalId : message.FriendlyName!;

        var vendorCaps = TryReadBleDiscoveryCapabilities(message);
        if (vendorCaps is not null)
        {
            return ClassifySensor(externalId, friendlyName, vendorCaps)
                ?? (TypedDiscoveredDevice)new DiscoveredUnknownDevice(externalId, friendlyName, null);
        }

        return new DiscoveredUnknownDevice(externalId, friendlyName, null);
    }

    private static DiscoveredSensorDevice? ClassifySensor(string externalId, string friendlyName, IReadOnlyList<string> caps)
    {
        bool Has(string c) => caps.Contains(c, StringComparer.OrdinalIgnoreCase);

        var temperature = Has("Temperature") ? new DiscoveredNumericFeature("temperature", "Temperature", false, Unit: "°C") : null;
        var humidity = Has("Humidity") ? new DiscoveredNumericFeature("humidity", "Humidity", false, Unit: "%") : null;
        var illuminance = Has("Illuminance") ? new DiscoveredNumericFeature("illuminance", "Illuminance", false, Unit: "lx") : null;
        var battery = Has("Battery") ? new DiscoveredNumericFeature("battery", "Battery", false, Unit: "%") : null;

        if (temperature is null && humidity is null && illuminance is null && battery is null)
        {
            return null;
        }

        return new DiscoveredSensorDevice(
            externalId,
            friendlyName,
            null,
            Temperature: temperature,
            Humidity: humidity,
            Illuminance: illuminance,
            BatteryLevel: battery);
    }

    private static IReadOnlyList<string>? TryReadBleDiscoveryCapabilities(DiscoveredDeviceMessage message)
    {
        if (message.Metadata is null || message.Metadata.Count == 0)
        {
            return null;
        }

        if (message.Metadata.TryGetValue(BleDiscoveryMetadataKey, out var value) && value is not null
            && TryParseJsonObject(value) is { } obj)
        {
            return ReadStringArray(obj, "capabilities");
        }

        return null;
    }

    private static JsonElement? TryParseJsonObject(object value)
    {
        try
        {
            switch (value)
            {
                case JsonElement { ValueKind: JsonValueKind.Object } objEl:
                    return objEl;
                case JsonElement { ValueKind: JsonValueKind.String } strEl:
                    return ParseObjectElement(strEl.GetString());
                case JsonElement:
                    return null;
                case string s:
                    return ParseObjectElement(s);
                default:
                    var serialized = JsonSerializer.SerializeToElement(value, BluetoothJson.Object);
                    return serialized.ValueKind == JsonValueKind.Object ? serialized : null;
            }
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement? ParseObjectElement(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
    }

    private static IReadOnlyList<string> ReadStringArray(JsonElement obj, string property)
    {
        if (obj.TryGetProperty(property, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            return arr.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!)
                .ToArray();
        }

        return Array.Empty<string>();
    }
}
