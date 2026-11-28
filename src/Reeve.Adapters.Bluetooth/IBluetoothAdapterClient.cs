namespace Reeve.Adapters.Bluetooth;

public interface IBluetoothAdapterClient
{
    event EventHandler<BleSighting> AdvertisementReceived;
    event EventHandler<string> ScanLost;
    Task StartDiscoveryAsync(CancellationToken ct);
    Task StopDiscoveryAsync(CancellationToken ct);
}
