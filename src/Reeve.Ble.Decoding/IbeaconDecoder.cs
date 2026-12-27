using System.Buffers.Binary;

namespace Reeve.Ble.Decoding;

/// <summary>Decodes iBeacon advertisements (Apple manufacturer data, type 0x02, length 0x15): the proximity UUID,
/// major, minor and measured power, and a distance estimated from the measured power and the RSSI of the frame.
/// Beacons that carry measurements instead of an identity in major and minor (Tilt hydrometers) are not claimed.</summary>
public class IbeaconDecoder : IBleDecoder
{
    /// <summary>The capability every decoded iBeacon carries.</summary>
    public const string Capability = "IBeacon";

    /// <summary>The telemetry key of the estimated distance in metres. It follows the RSSI, so it changes with
    /// nearly every frame.</summary>
    public const string DistanceKey = "distance";

    /// <summary>The telemetry key that says the beacon was heard. The decoder only ever sets it to true; a host that
    /// stops hearing the beacon reports false itself.</summary>
    public const string PresenceKey = "presence";

    /// <summary>The vendor every decoded iBeacon carries.</summary>
    public const string VendorName = "iBeacon";

    private const string UuidKey = "ibeacon_uuid";
    private const string MajorKey = "ibeacon_major";
    private const string MinorKey = "ibeacon_minor";
    private const string MeasuredPowerKey = "measured_power";

    /// <summary>The telemetry keys that describe the beacon: its identity, its measured power and its distance. A
    /// beacon may change any of them with every frame, so a host that publishes on change should not count them as
    /// a change.</summary>
    public static IReadOnlySet<string> DetailKeys { get; } =
        new HashSet<string>(StringComparer.Ordinal) { UuidKey, MajorKey, MinorKey, MeasuredPowerKey, DistanceKey };

    public string Name => VendorName;
    private const ushort AppleCompanyId = 0x004C;
    private const int FrameLength = 23;
    private const double MaxDistanceMeters = 400.0;

    private static readonly HashSet<Guid> MeasurementBeacons =
    [
        new("1ca92e23-f087-4df7-b9a2-fd4b716a4bf6"),
        new("a495bb10-c5b1-4b44-b512-1370f02d74de"),
        new("a495bb20-c5b1-4b44-b512-1370f02d74de"),
        new("a495bb30-c5b1-4b44-b512-1370f02d74de"),
        new("a495bb40-c5b1-4b44-b512-1370f02d74de"),
        new("a495bb50-c5b1-4b44-b512-1370f02d74de"),
        new("a495bb60-c5b1-4b44-b512-1370f02d74de"),
        new("a495bb70-c5b1-4b44-b512-1370f02d74de"),
        new("a495bb80-c5b1-4b44-b512-1370f02d74de")
    ];

    public bool CanDecode(BluetoothAdvertisement advertisement) => TryReadFrame(advertisement, out _, out _);

    public DeviceData Decode(BluetoothAdvertisement advertisement)
    {
        var telemetry = new Dictionary<string, object>();
        if (!TryReadFrame(advertisement, out var frame, out var uuid))
        {
            return new DeviceData(Name, null, advertisement.Name ?? Name, telemetry, []);
        }

        int major = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(18, 2));
        int minor = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(20, 2));
        int measuredPower = (sbyte)frame[22];

        telemetry[PresenceKey] = true;
        telemetry[UuidKey] = uuid.ToString();
        telemetry[MajorKey] = major;
        telemetry[MinorKey] = minor;
        telemetry[MeasuredPowerKey] = measuredPower;
        if (EstimateDistanceMeters(measuredPower, advertisement.Rssi) is { } distance)
        {
            telemetry[DistanceKey] = (int)Math.Round(distance);
        }

        return new DeviceData(
            Vendor: Name,
            ProductId: uuid.ToString(),
            FriendlyName: string.IsNullOrWhiteSpace(advertisement.Name) ? $"iBeacon {major}/{minor}" : advertisement.Name,
            Telemetry: telemetry,
            Capabilities: [Capability]);
    }

    /// <summary>The distance in metres between the receiver and a beacon, from the power the beacon measures at one
    /// metre and the received signal strength, capped at 400 m. Null when either value is zero.</summary>
    public static double? EstimateDistanceMeters(int measuredPower, int rssi)
    {
        if (measuredPower == 0 || rssi == 0)
        {
            return null;
        }

        var ratio = (double)rssi / measuredPower;
        var distance = ratio < 1.0 ? Math.Pow(ratio, 10) : 0.89976 * Math.Pow(ratio, 7.7095) + 0.111;
        return Math.Min(distance, MaxDistanceMeters);
    }

    private static bool TryReadFrame(BluetoothAdvertisement advertisement, out byte[] frame, out Guid uuid)
    {
        uuid = Guid.Empty;
        if (!advertisement.ManufacturerData.TryGetValue(AppleCompanyId, out frame!)
            || frame.Length < FrameLength || frame[0] != 0x02 || frame[1] != 0x15)
        {
            frame = [];
            return false;
        }

        uuid = new Guid(frame.AsSpan(2, 16), bigEndian: true);
        return !MeasurementBeacons.Contains(uuid);
    }
}
