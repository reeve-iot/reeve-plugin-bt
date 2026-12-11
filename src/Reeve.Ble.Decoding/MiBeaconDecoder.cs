using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Reeve.Ble.Decoding;

public class MiBeaconDecoder : IBleDecoder
{
    public string Name => "MiBeacon";
    private const string VendorName = "Xiaomi";
    private const string MiServiceUuid = "0000fe95-0000-1000-8000-00805f9b34fb";
    private readonly IBindkeyStore _bindkeyStore;
    private readonly ILogger<MiBeaconDecoder> _logger;
    private readonly IBleDecodeMetrics _metrics;

    public MiBeaconDecoder(IBindkeyStore bindkeyStore, ILogger<MiBeaconDecoder> logger, IBleDecodeMetrics? metrics = null)
    {
        _bindkeyStore = bindkeyStore;
        _logger = logger;
        _metrics = metrics ?? NoopBleDecodeMetrics.Instance;
    }

    public bool CanDecode(BluetoothAdvertisement advertisement)
    {
        return advertisement.ServiceData.ContainsKey(MiServiceUuid);
    }

    public DeviceData Decode(BluetoothAdvertisement advertisement)
    {
        var data = advertisement.ServiceData[MiServiceUuid];
        if (data.Length < 5) return CreateGeneric(advertisement);

        var frameControl = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0, 2));
        var productId = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(2, 2));
        var frameCounter = data[4];

        bool isEncrypted = (frameControl & 0x08) != 0;
        bool hasMac = (frameControl & 0x10) != 0;
        bool hasCapability = (frameControl & 0x20) != 0;
        bool hasObject = (frameControl & 0x40) != 0;

        var telemetry = new Dictionary<string, object>();
        var capabilities = new List<string>();

        int offset = 5;
        if (hasMac) offset += 6;
        if (hasCapability) offset += 1;

        if (hasObject && offset < data.Length)
        {
            var objectData = data.AsSpan(offset);
            if (isEncrypted)
                ParseEncryptedObjects(advertisement.Address, objectData, productId, frameCounter, telemetry, capabilities);
            else
                ParseObjects(objectData, telemetry, capabilities);
        }

        return new DeviceData(
            Vendor: VendorName,
            ProductId: productId.ToString("X4"),
            FriendlyName: GetProductName(productId) ?? advertisement.Name ?? $"Mi {productId:X4}",
            Telemetry: telemetry,
            Capabilities: capabilities.Distinct().ToArray()
        );
    }

    private void ParseEncryptedObjects(string address, ReadOnlySpan<byte> objectData, ushort productId, byte frameCounter,
        Dictionary<string, object> telemetry, List<string> capabilities)
    {
        var bindkey = _bindkeyStore.GetBindkey(address);
        if (bindkey == null)
        {
            _metrics.RecordDecryptionFailure(VendorName);
            _logger.LogDebug("Encrypted MiBeacon received but no bindkey found for device");
            return;
        }

        try
        {
            var decrypted = Decrypt(objectData, address, productId, frameCounter, bindkey);
            ParseObjects(decrypted, telemetry, capabilities);
        }
        catch (Exception ex)
        {
            _metrics.RecordDecryptionFailure(VendorName);
            _logger.LogDebug(ex, "Failed to decrypt MiBeacon frame");
        }
    }

    private static byte[] Decrypt(ReadOnlySpan<byte> objectData, string address, ushort productId, byte frameCounter, byte[] bindkey)
    {
        if (objectData.Length < 7)
            throw new InvalidOperationException($"Encrypted MiBeacon payload too short ({objectData.Length} bytes).");

        int cipherLen = objectData.Length - 7;
        var ciphertext = objectData.Slice(0, cipherLen).ToArray();
        var extendedCounter = objectData.Slice(cipherLen, 3);
        var mic = objectData.Slice(cipherLen + 3, 4).ToArray();

        var nonce = new byte[12];
        ParseMac(address).CopyTo(nonce, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(nonce.AsSpan(6, 2), productId);
        nonce[8] = frameCounter;
        extendedCounter.CopyTo(nonce.AsSpan(9, 3));

        var associatedData = new byte[] { 0x11 };

        return CryptoUtils.DecryptAesCcm(ciphertext, bindkey, nonce, associatedData, mic);
    }

    private static byte[] ParseMac(string address)
    {
        return address.Split(':').Select(x => Convert.ToByte(x, 16)).Reverse().ToArray();
    }

    private static void ParseObjects(ReadOnlySpan<byte> data, Dictionary<string, object> telemetry, List<string> capabilities)
    {
        int pos = 0;
        while (pos + 3 <= data.Length)
        {
            ushort objectId = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos, 2));
            byte length = data[pos + 2];
            pos += 3;

            if (pos + length > data.Length) break;

            var value = data.Slice(pos, length);
            pos += length;

            switch (objectId)
            {
                case 0x1004 when length >= 2:
                    telemetry["temperature"] = BinaryPrimitives.ReadInt16LittleEndian(value) / 10.0;
                    capabilities.Add("Temperature");
                    break;
                case 0x1006 when length >= 2:
                    telemetry["humidity"] = BinaryPrimitives.ReadUInt16LittleEndian(value) / 10.0;
                    capabilities.Add("Humidity");
                    break;
                case 0x1007 when length >= 3:
                    telemetry["illuminance"] = (uint)(value[0] | (value[1] << 8) | (value[2] << 16));
                    capabilities.Add("Illuminance");
                    break;
                case 0x1008 when length >= 1:
                    telemetry["moisture"] = (int)value[0];
                    capabilities.Add("Moisture");
                    break;
                case 0x1009 when length >= 2:
                    telemetry["conductivity"] = BinaryPrimitives.ReadUInt16LittleEndian(value);
                    capabilities.Add("Conductivity");
                    break;
                case 0x100A when length >= 1:
                    telemetry["battery"] = (int)value[0];
                    capabilities.Add("Battery");
                    break;
                case 0x100D when length >= 4:
                    telemetry["temperature"] = BinaryPrimitives.ReadInt16LittleEndian(value.Slice(0, 2)) / 10.0;
                    telemetry["humidity"] = BinaryPrimitives.ReadUInt16LittleEndian(value.Slice(2, 2)) / 10.0;
                    capabilities.Add("Temperature");
                    capabilities.Add("Humidity");
                    break;
                case 0x1015 when length >= 1:
                    telemetry["smoke"] = value[0] != 0;
                    capabilities.Add("Smoke");
                    break;
            }
        }
    }

    private static string? GetProductName(ushort productId) => productId switch
    {
        0x01AA => "LYWSDCGQ",
        0x045B => "LYWSD02",
        0x055B => "LYWSD03MMC",
        0x16E4 => "LYWSD02MMC",
        0x2542 => "LYWSD02MMC",
        0x0347 => "CGG1",
        0x0576 => "CGD1",
        0x066F => "CGDK2",
        0x4F59 => "CGDK3",
        0x0387 => "MHO-C401",
        0x06D3 => "MHO-C303",
        0x2832 => "MJWSD05MMC",
        0x4C47 => "MJWSD05MMC",
        0x55B5 => "MJWSD06MMC",
        0x5BEA => "MJWSD06MMC",
        0x0098 => "HHCCJCY01",
        0x015D => "HHCCPOT002",
        0x0997 => "JTYJGD03MI",
        _ => null
    };

    private static DeviceData CreateGeneric(BluetoothAdvertisement advertisement) => new(
        Vendor: VendorName,
        ProductId: null,
        FriendlyName: advertisement.Name ?? "Mi Device",
        Telemetry: new Dictionary<string, object>(),
        Capabilities: Array.Empty<string>()
    );
}
