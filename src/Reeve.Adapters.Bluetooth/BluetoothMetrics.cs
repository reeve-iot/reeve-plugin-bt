using System.Diagnostics.Metrics;
using Reeve.Ble.Decoding;

namespace Reeve.Adapters.Bluetooth;

public sealed class BluetoothMetrics : IDisposable, IBleDecodeMetrics
{
    public const string MeterName = "Reeve.Adapters.Bluetooth";

    private readonly Meter _meter;
    private readonly Counter<long> _advertisements;
    private readonly Counter<long> _decryptionFailures;

    public BluetoothMetrics(IMeterFactory meterFactory)
    {
        _meter = meterFactory.Create(MeterName);

        _advertisements = _meter.CreateCounter<long>(
            "reeve_ble_advertisements_total",
            description: "Total number of BLE advertisements processed.");

        _decryptionFailures = _meter.CreateCounter<long>(
            "reeve_ble_decryption_failures_total",
            description: "Total number of BLE decryption failures.");
    }

    public void RecordAdvertisement(string decoder, string result)
    {
        _advertisements.Add(1, 
            new KeyValuePair<string, object?>("decoder", decoder),
            new KeyValuePair<string, object?>("result", result));
    }

    public void RecordDecryptionFailure(string vendor)
    {
        _decryptionFailures.Add(1, new KeyValuePair<string, object?>("vendor", vendor));
    }

    public void Dispose() => _meter.Dispose();
}
