namespace Reeve.Adapters.Bluetooth;

/// <summary>The org.bluez.Device1 properties the adapter reads, detached from the D-Bus wire types.</summary>
/// <remarks>An absent RSSI reads as 0, as it did with Linux.Bluetooth.</remarks>
internal sealed record BleDeviceProperties
{
    public required string Address { get; init; }
    public string? AddressType { get; init; }
    public string? Name { get; init; }
    public short Rssi { get; init; }
    public bool Paired { get; init; }
    public bool Trusted { get; init; }
    public bool Connected { get; init; }
    public IReadOnlyDictionary<ushort, byte[]>? ManufacturerData { get; init; }
    public IReadOnlyDictionary<string, byte[]>? ServiceData { get; init; }
}

/// <summary>A PropertiesChanged signal: the names of the changed properties, with the values the adapter reads.</summary>
internal sealed record BlePropertyChanges(IReadOnlyList<KeyValuePair<string, object?>> Changed)
{
    public static BlePropertyChanges ForProperty(string name, object? value) => new([new(name, value)]);
}
