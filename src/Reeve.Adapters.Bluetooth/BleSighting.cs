using Reeve.Ble.Decoding;

namespace Reeve.Adapters.Bluetooth;

public sealed record BleSighting(BluetoothAdvertisement Advertisement, bool StableAddress)
{
    public static bool IsStableAddress(string address, string? addressType)
    {
        if (!string.Equals(addressType, "random", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return address.Length >= 2
            && byte.TryParse(address.AsSpan(0, 2), System.Globalization.NumberStyles.HexNumber, null, out var msb)
            && (msb & 0xC0) == 0xC0;
    }
}
