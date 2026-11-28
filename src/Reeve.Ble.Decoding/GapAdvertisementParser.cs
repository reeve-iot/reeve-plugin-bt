using System.Buffers.Binary;
using System.Text;

namespace Reeve.Ble.Decoding;

/// <summary>The BLE advertisement extracted from a raw GAP byte stream. Service/manufacturer data are
/// keyed by their 16-bit identifiers; a host mapper expands the service UUID to 128-bit form when building a <see cref="BluetoothAdvertisement"/>.</summary>
public sealed record GapAdvertisement(
    string? LocalName,
    IReadOnlyDictionary<ushort, byte[]> ManufacturerData,
    IReadOnlyDictionary<ushort, byte[]> ServiceData);

/// <summary>Walks the GAP AD TLV structure (<c>[length][type][value...]</c>), extracting Service Data-16bit,
/// Manufacturer Specific, and local-name records. Malformed/truncated input is dropped safely (never throws); a zero-length record ends the walk.</summary>
public static class GapAdvertisementParser
{
    public static GapAdvertisement Parse(ReadOnlySpan<byte> gap)
    {
        string? localName = null;
        var manufacturerData = new Dictionary<ushort, byte[]>();
        var serviceData = new Dictionary<ushort, byte[]>();

        var pos = 0;
        while (pos < gap.Length)
        {
            int length = gap[pos];
            if (length == 0)
            {
                break;
            }

            if (pos + 1 + length > gap.Length)
            {
                break;
            }

            var type = gap[pos + 1];
            var value = gap.Slice(pos + 2, length - 1);

            switch (type)
            {
                case 0x08:
                case 0x09:
                    localName = Encoding.UTF8.GetString(value);
                    break;
                case 0x16 when value.Length >= 2:
                    var uuid = BinaryPrimitives.ReadUInt16LittleEndian(value.Slice(0, 2));
                    serviceData[uuid] = value.Slice(2).ToArray();
                    break;
                case 0xFF when value.Length >= 2:
                    var company = BinaryPrimitives.ReadUInt16LittleEndian(value.Slice(0, 2));
                    manufacturerData[company] = value.Slice(2).ToArray();
                    break;
            }

            pos += 1 + length;
        }

        return new GapAdvertisement(localName, manufacturerData, serviceData);
    }
}
