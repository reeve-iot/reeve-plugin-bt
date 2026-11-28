namespace Reeve.Ble.Decoding;

/// <summary>Transport-agnostic BLE advertisement the decoders consume; each host (BlueZ D-Bus,
/// ESPHome proto/raw GAP) maps its own wire format into this record.</summary>
public record BluetoothAdvertisement(
    string Address,
    string? Name,
    short Rssi,
    IDictionary<ushort, byte[]> ManufacturerData,
    IDictionary<string, byte[]> ServiceData,
    DateTimeOffset Timestamp
);
