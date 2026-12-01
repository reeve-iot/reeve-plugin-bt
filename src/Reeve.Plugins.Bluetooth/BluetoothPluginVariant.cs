namespace Reeve.Plugins.Bluetooth;

internal static class BluetoothPluginVariant
{
#if HOST_BLUEZ
    public const string PluginTypeId = "bluetooth-host";
    public const string DisplayName = "Bluetooth LE (host BlueZ)";
    public const string Description =
        "Connect Bluetooth Low Energy sensors and devices to Reeve through the host's BlueZ, without root.";
#else
    public const string PluginTypeId = "bluetooth";
    public const string DisplayName = "Bluetooth LE";
    public const string Description =
        "Connect Bluetooth Low Energy sensors and devices to Reeve through a local radio.";
#endif
}
