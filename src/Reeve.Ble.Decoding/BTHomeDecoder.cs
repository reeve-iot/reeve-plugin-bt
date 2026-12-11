using System.Buffers.Binary;

namespace Reeve.Ble.Decoding;

public class BTHomeDecoder : IBleDecoder
{
    public string Name => "BTHome";
    private const string BTHomeServiceUuid = "0000fcd2-0000-1000-8000-00805f9b34fb";
    private const byte CommandObject = 0x3B;
    private const byte TextObject = 0x53;
    private const byte RawObject = 0x54;
    private static readonly byte[] FixedLengths = BuildFixedLengths();

    public bool CanDecode(BluetoothAdvertisement advertisement)
    {
        return advertisement.ServiceData.ContainsKey(BTHomeServiceUuid);
    }

    public DeviceData Decode(BluetoothAdvertisement advertisement)
    {
        var data = advertisement.ServiceData[BTHomeServiceUuid];

        if (data.Length < 1) return CreateGeneric(advertisement);

        byte control = data[0];
        bool encrypted = (control & 0x01) != 0;
        int version = (control >> 5) & 0x07;

        if (version != 2) return CreateGeneric(advertisement);
        if (encrypted)
        {
            return CreateGeneric(advertisement);
        }

        var telemetry = new Dictionary<string, object>();
        var capabilities = new List<string>();
        ReadObjects(data, telemetry, capabilities);

        return new DeviceData(
            Vendor: "BTHome",
            ProductId: "v2",
            FriendlyName: advertisement.Name ?? "BTHome Device",
            Telemetry: telemetry,
            Capabilities: capabilities.Distinct().ToArray()
        );
    }

    private static void ReadObjects(byte[] data, Dictionary<string, object> telemetry, List<string> capabilities)
    {
        int pos = 1;
        while (pos < data.Length && TryFrameObject(data, pos, out var valueStart, out var valueLength))
        {
            ReadObject(data[pos], data.AsSpan(valueStart, valueLength), telemetry, capabilities);
            pos = valueStart + valueLength;
        }
    }

    private static bool TryFrameObject(byte[] data, int pos, out int valueStart, out int valueLength)
    {
        byte objectId = data[pos];
        valueStart = pos + 1;
        if (objectId is TextObject or RawObject or CommandObject)
        {
            if (valueStart >= data.Length)
            {
                valueLength = 0;
                return false;
            }

            valueLength = objectId == CommandObject ? 1 + (data[valueStart] & 0x1F) : data[valueStart];
            valueStart++;
        }
        else
        {
            valueLength = FixedLengths[objectId];
            if (valueLength == 0) return false;
        }

        return valueStart + valueLength <= data.Length;
    }

    private static void ReadObject(byte objectId, ReadOnlySpan<byte> value, Dictionary<string, object> telemetry, List<string> capabilities)
    {
        switch (objectId)
        {
            case 0x01:
                telemetry["battery"] = (int)value[0];
                capabilities.Add("Battery");
                break;
            case 0x02:
                SetTemperature(BinaryPrimitives.ReadInt16LittleEndian(value) * 0.01);
                break;
            case 0x45:
                SetTemperature(BinaryPrimitives.ReadInt16LittleEndian(value) * 0.1);
                break;
            case 0x57:
                SetTemperature((sbyte)value[0]);
                break;
            case 0x58:
                SetTemperature((sbyte)value[0] * 0.35);
                break;
            case 0x03:
                SetHumidity(BinaryPrimitives.ReadUInt16LittleEndian(value) * 0.01);
                break;
            case 0x2E:
                SetHumidity(value[0]);
                break;
        }

        void SetTemperature(double celsius)
        {
            telemetry["temperature"] = celsius;
            capabilities.Add("Temperature");
        }

        void SetHumidity(double percent)
        {
            telemetry["humidity"] = percent;
            capabilities.Add("Humidity");
        }
    }

    private static byte[] BuildFixedLengths()
    {
        var lengths = new byte[256];
        Set(1, 0x00, 0x01, 0x09, 0x0F, 0x10, 0x11, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E,
            0x1F, 0x20, 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x29, 0x2A, 0x2B, 0x2C, 0x2D, 0x2E, 0x2F,
            0x3A, 0x46, 0x57, 0x58, 0x59, 0x60, 0x64, 0x65);
        Set(2, 0x02, 0x03, 0x06, 0x07, 0x08, 0x0C, 0x0D, 0x0E, 0x12, 0x13, 0x14, 0x3C, 0x3D, 0x3F, 0x40, 0x41,
            0x43, 0x44, 0x45, 0x47, 0x48, 0x49, 0x4A, 0x51, 0x52, 0x56, 0x5A, 0x5D, 0x5E, 0x5F, 0x61, 0xF0);
        Set(3, 0x04, 0x05, 0x0A, 0x0B, 0x42, 0x4B, 0xF2);
        Set(4, 0x3E, 0x4C, 0x4D, 0x4E, 0x4F, 0x50, 0x55, 0x5B, 0x5C, 0x62, 0x63, 0xF1);
        return lengths;

        void Set(byte length, params byte[] objectIds)
        {
            foreach (var id in objectIds) lengths[id] = length;
        }
    }

    private static DeviceData CreateGeneric(BluetoothAdvertisement advertisement) => new(
        Vendor: "BTHome",
        ProductId: null,
        FriendlyName: advertisement.Name ?? "BTHome Device",
        Telemetry: new Dictionary<string, object>(),
        Capabilities: Array.Empty<string>()
    );
}
