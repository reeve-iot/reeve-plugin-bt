namespace Reeve.Adapters.Bluetooth;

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

internal sealed record BlePropertyChanges(IReadOnlyList<KeyValuePair<string, object?>> Changed)
{
    public static BlePropertyChanges ForProperty(string name, object? value) => new([new(name, value)]);
}
