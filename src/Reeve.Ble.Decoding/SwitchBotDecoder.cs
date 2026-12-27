using System.Buffers.Binary;

namespace Reeve.Ble.Decoding;

/// <summary>Decodes the readings SwitchBot sensors broadcast: the meters, the Hub 2, and the motion, contact and
/// water leak sensors. The model is the device type in the first byte of the service data (0xFD3D, or 0x0D00 on
/// old firmware), which arrives in the scan response, so an advertisement without service data is not decoded.
/// Devices that need a connection to be useful (bots, curtains, plugs, locks, lights) are left to other decoders.</summary>
public class SwitchBotDecoder : IBleDecoder
{
    public string Name => "SwitchBot";
    private const string VendorName = "SwitchBot";
    private const string ServiceUuid = "0000fd3d-0000-1000-8000-00805f9b34fb";
    private const string LegacyServiceUuid = "00000d00-0000-1000-8000-00805f9b34fb";
    private const ushort CompanyId = 0x0969;
    private const int MaxCo2Ppm = 9999;

    private static readonly int[] Hub2LuxByLightLevel =
    [
        0, 0, 10, 20, 30, 40, 50, 60, 70, 80, 90, 105, 205, 317, 416, 510, 610, 707, 801, 897, 1023, 1091
    ];

    private enum Kind
    {
        Meter,
        MeterCo2,
        Hub2,
        Motion,
        Contact,
        Leak
    }

    private readonly record struct Model(Kind Kind, string Product);

    public bool CanDecode(BluetoothAdvertisement advertisement) => TryIdentify(advertisement, out _, out _);

    public DeviceData Decode(BluetoothAdvertisement advertisement)
    {
        var telemetry = new Dictionary<string, object>();
        if (!TryIdentify(advertisement, out var model, out var service))
        {
            return Result(advertisement.Name ?? "SwitchBot Device", null, telemetry);
        }

        ReadOnlySpan<byte> manufacturer = advertisement.ManufacturerData.TryGetValue(CompanyId, out var data) ? data : [];
        switch (model.Kind)
        {
            case Kind.Meter:
                ReadMeter(service, manufacturer, telemetry);
                break;
            case Kind.MeterCo2:
                ReadMeter(service, manufacturer, telemetry);
                ReadCo2(manufacturer, telemetry);
                break;
            case Kind.Hub2:
                ReadHub2(manufacturer, telemetry);
                break;
            case Kind.Motion:
                ReadMotion(service, manufacturer, telemetry);
                break;
            case Kind.Contact:
                ReadContact(service, manufacturer, telemetry);
                break;
            case Kind.Leak:
                ReadLeak(manufacturer, telemetry);
                break;
        }

        return Result($"SwitchBot {model.Product}", model.Product, telemetry);
    }

    private static bool TryIdentify(BluetoothAdvertisement advertisement, out Model model, out byte[] service)
    {
        model = default;
        if ((!advertisement.ServiceData.TryGetValue(ServiceUuid, out service!)
             && !advertisement.ServiceData.TryGetValue(LegacyServiceUuid, out service!))
            || service.Length == 0)
        {
            service = [];
            return false;
        }

        if (ModelOf((byte)(service[0] & 0x7F)) is not { } known)
        {
            return false;
        }

        model = known;
        return true;
    }

    private static Model? ModelOf(byte deviceType) => deviceType switch
    {
        (byte)'T' or (byte)'t' => new Model(Kind.Meter, "Meter"),
        (byte)'i' or (byte)'I' => new Model(Kind.Meter, "Meter Plus"),
        (byte)'w' or (byte)'W' => new Model(Kind.Meter, "Indoor/Outdoor Thermo-Hygrometer"),
        (byte)'4' or 0x14 => new Model(Kind.Meter, "Meter Pro"),
        (byte)'5' or 0x15 => new Model(Kind.MeterCo2, "Meter Pro CO2"),
        (byte)'v' or (byte)'V' => new Model(Kind.Hub2, "Hub 2"),
        (byte)'s' or (byte)'S' => new Model(Kind.Motion, "Motion Sensor"),
        (byte)'d' or (byte)'D' => new Model(Kind.Contact, "Contact Sensor"),
        (byte)'&' or 0x06 => new Model(Kind.Leak, "Water Leak Detector"),
        _ => null
    };

    private static void ReadMeter(ReadOnlySpan<byte> service, ReadOnlySpan<byte> manufacturer, Dictionary<string, object> telemetry)
    {
        var climate = manufacturer.Length >= 11 ? manufacturer.Slice(8, 3)
            : service.Length >= 6 ? service.Slice(3, 3)
            : [];
        if (!ReadClimate(climate, telemetry))
        {
            return;
        }

        if (service.Length >= 3)
        {
            telemetry["battery"] = service[2] & 0x7F;
        }
    }

    private static void ReadCo2(ReadOnlySpan<byte> manufacturer, Dictionary<string, object> telemetry)
    {
        if (telemetry.Count == 0 || manufacturer.Length < 15)
        {
            return;
        }

        int co2 = BinaryPrimitives.ReadUInt16BigEndian(manufacturer.Slice(13, 2));
        if (co2 <= MaxCo2Ppm)
        {
            telemetry["co2"] = co2;
        }
    }

    private static void ReadHub2(ReadOnlySpan<byte> manufacturer, Dictionary<string, object> telemetry)
    {
        if (manufacturer.Length < 16 || !ReadClimate(manufacturer.Slice(13, 3), telemetry))
        {
            return;
        }

        var lightLevel = manufacturer[12] & 0x1F;
        telemetry["illuminance"] = lightLevel < Hub2LuxByLightLevel.Length ? Hub2LuxByLightLevel[lightLevel] : 0;
    }

    private static bool ReadClimate(ReadOnlySpan<byte> climate, Dictionary<string, object> telemetry)
    {
        if (climate.Length < 3)
        {
            return false;
        }

        var magnitude = (climate[1] & 0x7F) + (climate[0] & 0x0F) / 10.0;
        var humidity = climate[2] & 0x7F;
        if (magnitude == 0 && humidity == 0)
        {
            return false;
        }

        telemetry["temperature"] = (climate[1] & 0x80) != 0 ? magnitude : -magnitude;
        telemetry["humidity"] = (double)humidity;
        return true;
    }

    private static void ReadMotion(ReadOnlySpan<byte> service, ReadOnlySpan<byte> manufacturer, Dictionary<string, object> telemetry)
    {
        if (service.Length >= 6)
        {
            telemetry["motion"] = (service[1] & 0x40) != 0;
            telemetry["battery"] = service[2] & 0x7F;
        }

        if (manufacturer.Length >= 8)
        {
            telemetry["motion"] = (manufacturer[7] & 0x40) != 0;
        }
    }

    private static void ReadContact(ReadOnlySpan<byte> service, ReadOnlySpan<byte> manufacturer, Dictionary<string, object> telemetry)
    {
        if (manufacturer.Length >= 13)
        {
            telemetry["motion"] = (manufacturer[7] & 0x80) != 0;
            telemetry["contact"] = (manufacturer[7] & 0x30) != 0;
        }
        else if (service.Length >= 9)
        {
            telemetry["motion"] = (service[1] & 0x40) != 0;
            telemetry["contact"] = (service[3] & 0x06) != 0;
        }
        else
        {
            return;
        }

        if (service.Length >= 3)
        {
            telemetry["battery"] = service[2] & 0x7F;
        }
    }

    private static void ReadLeak(ReadOnlySpan<byte> manufacturer, Dictionary<string, object> telemetry)
    {
        if (manufacturer.Length < 9)
        {
            return;
        }

        telemetry["leak"] = (manufacturer[8] & 0x01) != 0;
        telemetry["tamper"] = (manufacturer[8] & 0x02) != 0;
        telemetry["battery"] = manufacturer[7] & 0x7F;
        telemetry["battery_low"] = (manufacturer[7] & 0x80) != 0;
    }

    private static DeviceData Result(string friendlyName, string? product, Dictionary<string, object> telemetry) => new(
        Vendor: VendorName,
        ProductId: product,
        FriendlyName: friendlyName,
        Telemetry: telemetry,
        Capabilities: telemetry.Keys.Select(CapabilityOf).ToArray());

    private static string CapabilityOf(string telemetryKey) => telemetryKey switch
    {
        "temperature" => "Temperature",
        "humidity" => "Humidity",
        "battery" => "Battery",
        "illuminance" => "Illuminance",
        "co2" => "Co2",
        "motion" => "Motion",
        "contact" => "Contact",
        "leak" => "Leak",
        "tamper" => "Tamper",
        _ => "BatteryLow"
    };
}
