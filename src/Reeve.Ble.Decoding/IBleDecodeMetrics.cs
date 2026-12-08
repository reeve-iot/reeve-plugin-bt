namespace Reeve.Ble.Decoding;

/// <summary>Metrics seam for the decode core, keeping the library dependency-light. A host implements it for real
/// counters, or passes <see cref="NoopBleDecodeMetrics.Instance"/>; a decoder fault arrives as result <c>error</c>.</summary>
public interface IBleDecodeMetrics
{
    void RecordAdvertisement(string decoder, string result);
    void RecordDecryptionFailure(string vendor);
}

/// <summary>No-op metrics sink used when a host supplies none.</summary>
public sealed class NoopBleDecodeMetrics : IBleDecodeMetrics
{
    public static readonly NoopBleDecodeMetrics Instance = new();
    private NoopBleDecodeMetrics() { }

    public void RecordAdvertisement(string decoder, string result) { }
    public void RecordDecryptionFailure(string vendor) { }
}
