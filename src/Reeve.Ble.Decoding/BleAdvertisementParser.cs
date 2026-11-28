namespace Reeve.Ble.Decoding;

/// <summary>Decodes one vendor's advertisements. The bytes come from any transmitter in radio range, so
/// <see cref="Decode"/> must never throw; <see cref="BleAdvertisementParser"/> contains any decoder that does.</summary>
public interface IBleDecoder
{
    string Name { get; }
    bool CanDecode(BluetoothAdvertisement advertisement);
    DeviceData Decode(BluetoothAdvertisement advertisement);
}

public record DeviceData(
    string? Vendor,
    string? ProductId,
    string? FriendlyName,
    IDictionary<string, object> Telemetry,
    string[] Capabilities
);

public class BleAdvertisementParser
{
    private readonly IEnumerable<IBleDecoder> _decoders;
    private readonly IBleDecodeMetrics _metrics;

    public BleAdvertisementParser(IEnumerable<IBleDecoder> decoders, IBleDecodeMetrics? metrics = null)
    {
        _decoders = decoders;
        _metrics = metrics ?? NoopBleDecodeMetrics.Instance;
    }

    /// <summary>Never null: an advert no decoder claims, or one whose decoder throws (counted as its <c>error</c>),
    /// comes back as a <c>Generic</c> result with no capabilities. A host keeping sensor state gates on those.</summary>
    public DeviceData Parse(BluetoothAdvertisement advertisement)
    {
        foreach (var decoder in _decoders)
        {
            DeviceData data;
            try
            {
                if (!decoder.CanDecode(advertisement)) continue;
                data = decoder.Decode(advertisement);
            }
            catch (Exception)
            {
                _metrics.RecordAdvertisement(decoder.Name, "error");
                return Generic(advertisement);
            }

            _metrics.RecordAdvertisement(decoder.Name, "success");
            return data;
        }

        _metrics.RecordAdvertisement("generic", "success");
        return Generic(advertisement);
    }

    private static DeviceData Generic(BluetoothAdvertisement advertisement) => new(
        Vendor: "Generic",
        ProductId: null,
        FriendlyName: advertisement.Name ?? advertisement.Address,
        Telemetry: new Dictionary<string, object>(),
        Capabilities: Array.Empty<string>()
    );
}
