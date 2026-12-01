using Reeve.Adapters.Bluetooth.BlueZ;
using Tmds.DBus.Protocol;

namespace Reeve.Adapters.Bluetooth;

internal static class BlueZConvert
{
    public static BleDeviceProperties ToDeviceProperties(INullableDevice1Properties props) => new()
    {
        Address = props.Address ?? string.Empty,
        AddressType = props.AddressType,
        Name = props.Name,
        Rssi = props.RSSI ?? 0,
        Paired = props.Paired ?? false,
        Trusted = props.Trusted ?? false,
        Connected = props.Connected ?? false,
        ManufacturerData = props.ManufacturerData is { } manufacturer ? Bytes(manufacturer) : null,
        ServiceData = props.ServiceData is { } service ? Bytes(service) : null,
    };

    /// <remarks>
    /// Only properties that carry a new value count. The generated Has*Changed flags are also true for invalidated
    /// properties, and BlueZ invalidates RSSI on every device when discovery stops or the adapter powers off; treating
    /// that as a change would re-emit stale advertisements (Linux.Bluetooth kept invalidations apart as well).
    /// </remarks>
    public static BlePropertyChanges ToChanges(IChangedDevice1Properties changes)
    {
        var changed = new List<KeyValuePair<string, object?>>(3);
        if (changes.RSSI is { } rssi) changed.Add(new("RSSI", rssi));
        if (changes.ManufacturerData is { } manufacturer) changed.Add(new("ManufacturerData", manufacturer));
        if (changes.ServiceData is { } service) changed.Add(new("ServiceData", service));
        if (changes.Connected is { } connected) changed.Add(new("Connected", connected));
        if (changes.Name is { } name) changed.Add(new("Name", name));
        return new BlePropertyChanges(changed);
    }

    public static BlePropertyChanges ToChanges(IChangedAdapter1Properties changes)
    {
        var changed = new List<KeyValuePair<string, object?>>(2);
        if (changes.Powered is { } powered) changed.Add(new("Powered", powered));
        if (changes.Discovering is { } discovering) changed.Add(new("Discovering", discovering));
        return new BlePropertyChanges(changed);
    }

    private static Dictionary<TKey, byte[]> Bytes<TKey>(Dictionary<TKey, VariantValue> values) where TKey : notnull
    {
        var bytes = new Dictionary<TKey, byte[]>(values.Count);
        foreach (var (key, value) in values)
        {
            if (value.Type == VariantValueType.Array && value.ItemType == VariantValueType.Byte)
            {
                bytes[key] = value.GetArray<byte>();
            }
        }

        return bytes;
    }
}
