using Reeve.Adapters.Protocol.Session.Client;

namespace Reeve.Adapters.Bluetooth;

public class BluetoothAdapterOptions
{
    public string AdapterName { get; set; } = "auto";

    public string GatewayUrl { get; set; } = string.Empty;

    public string WorkloadToken { get; set; } = string.Empty;

    public string SpecHash { get; set; } = string.Empty;

    public string AppVersion { get; set; } = "1.0.0";

    public string? ApiSchema { get; set; }

    public string? InstanceId { get; set; }

    public TimeSpan HealthPublishInterval { get; set; } = TimeSpan.FromSeconds(30);

    public int MinRssiDbm { get; set; } = -100;
    public string BindkeyStorePath { get; set; } = "/var/lib/reeve-bluetooth/bindkeys.dat";
    public int OfflineTimeoutMinutes { get; set; } = 10;

    public double ForgetAfterHours { get; set; } = 24;

    public int MaxTrackedDevices { get; set; } = 512;
    public bool RawAdvertisementLogging { get; set; } = false;

    public bool BleDiscoveryEnabled { get; set; } = true;
}
