using Tmds.DBus;

namespace Reeve.Adapters.Bluetooth;

internal static class BlueZScanLoss
{
    internal const string AdapterInterface = "org.bluez.Adapter1";
    internal const string DeviceInterface = "org.bluez.Device1";

    public static string? FromAdapterProperties(PropertyChanges changes)
    {
        foreach (var (name, value) in changes.Changed)
        {
            if (name == "Powered" && value is false)
            {
                return "the Bluetooth adapter was powered off";
            }
        }

        return null;
    }

    public static string? FromInterfacesRemoved(string adapterPath, string removedPath, string[] interfaces) =>
        removedPath == adapterPath && interfaces.Contains(AdapterInterface)
            ? "the Bluetooth adapter disappeared from BlueZ"
            : null;

    public static string? FromServiceOwner(string? newOwner) =>
        string.IsNullOrEmpty(newOwner) ? "bluetoothd left the bus" : null;
}
