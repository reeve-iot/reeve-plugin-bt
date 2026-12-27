using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Inbound;

namespace Reeve.Plugins.Bluetooth;

public static class BluetoothStateParser
{
    public static CanonicalDevice? Parse(
        TypedDiscoveredDevice discovered,
        Guid id,
        string sourceId,
        string friendlyName,
        string rawPayload,
        bool online,
        DateTimeOffset? lastUpdateUtc)
    {
        ArgumentNullException.ThrowIfNull(discovered);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(rawPayload);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var payload = new VendorPayload(document.RootElement);

            return discovered switch
            {
                DiscoveredSensorDevice sensor => ParseSensor(sensor, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                _ => null,
            };
        }
    }

    public static SensorDevice Away(DiscoveredSensorDevice beacon)
    {
        ArgumentNullException.ThrowIfNull(beacon);
        return new SensorDevice(Guid.Empty, beacon.SourceId, beacon.FriendlyName, Online: false, LastUpdateUtc: null, PresenceDetected: false);
    }

    private static SensorDevice ParseSensor(
        DiscoveredSensorDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        return new SensorDevice(
            id, sourceId, friendlyName, online, ts,
            Temperature: ReadDoubleOrNull(p, d.Temperature?.StateKey),
            Humidity: ReadDoubleOrNull(p, d.Humidity?.StateKey),
            Illuminance: ReadDoubleOrNull(p, d.Illuminance?.StateKey),
            Pressure: null,
            MotionDetected: d.MotionDetected is { } m ? p.GetToggle(m.StateKey) : null,
            BatteryLevel: ReadDoubleOrNull(p, d.BatteryLevel?.StateKey),
            BatteryLow: d.BatteryLow is { } bl ? p.GetToggle(bl.StateKey) : null,
            LinkQuality: null,
            UnmappedProperties: MapUnmappedOrNull(d.UnmappedProperties, p),
            ContactOpen: d.ContactOpen is { } contact ? p.GetToggle(contact.StateKey) : null,
            Co2: ReadDoubleOrNull(p, d.Co2?.StateKey),
            LeakDetected: d.LeakDetected is { } leak ? p.GetToggle(leak.StateKey) : null,
            TamperDetected: d.TamperDetected is { } tamper ? p.GetToggle(tamper.StateKey) : null,
            PresenceDetected: d.PresenceDetected is { } presence ? p.GetToggle(presence.StateKey) : null);
    }

    private static double? ReadDoubleOrNull(VendorPayload p, string? key) =>
        key is null ? null : p.GetDouble(key);

    private static List<CanonicalUnmappedProperty>? MapUnmappedOrNull(
        IReadOnlyCollection<DiscoveredUnmappedProperty>? properties, VendorPayload p)
    {
        if (properties is null || properties.Count == 0)
        {
            return null;
        }

        var result = new List<CanonicalUnmappedProperty>(properties.Count);
        foreach (var prop in properties)
        {
            if (!Enum.TryParse<UnmappedPropertyValueType>(prop.ValueType, ignoreCase: true, out var valueType))
            {
                valueType = UnmappedPropertyValueType.String;
            }

            result.Add(new CanonicalUnmappedProperty(
                prop.Key,
                valueType,
                p.GetString(prop.Key) ?? prop.CurrentValue,
                prop.DisplayName,
                prop.AllowedValues?.ToArray(),
                prop.IsControllable,
                prop.Unit,
                prop.Description));
        }

        return result;
    }
}
