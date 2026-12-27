using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace Reeve.Ble.Decoding.Tests;

public class SwitchBotRecordedAdvertisementTests
{
    private static readonly string[] ServiceUuids =
    [
        "0000fd3d-0000-1000-8000-00805f9b34fb",
        "00000d00-0000-1000-8000-00805f9b34fb"
    ];

    private static readonly HashSet<string> SensorModels =
    [
        "METER", "METER_PLUS", "INDOOR_OUTDOOR_THERMO_HYGROMETER", "METER_PRO", "METER_PRO_CO2", "HUB2",
        "MOTION_SENSOR", "CONTACT_SENSOR", "LEAK"
    ];

    private static readonly (string Recorded, string Reeve)[] Readings =
    [
        ("temperature", "temperature"),
        ("humidity", "humidity"),
        ("battery", "battery"),
        ("co2", "co2"),
        ("illuminance", "illuminance"),
        ("motion_detected", "motion"),
        ("contact_open", "contact"),
        ("leak", "leak"),
        ("tampered", "tamper"),
        ("low_battery", "battery_low")
    ];

    private static readonly Lazy<JsonElement[]> Corpus = new(() =>
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Recorded", "switchbot.json")));
        return document.RootElement.EnumerateArray().Select(e => e.Clone()).ToArray();
    });

    public static TheoryData<int> Frames => new(Enumerable.Range(0, Corpus.Value.Length));

    [Theory]
    [MemberData(nameof(Frames))]
    public void RecordedFrame_DecodesToTheReadingsHomeAssistantReports(int index)
    {
        var frame = Corpus.Value[index];
        var advertisement = ToAdvertisement(frame);

        var decoded = new BleAdvertisementParser([new SwitchBotDecoder()]).Parse(advertisement);

        var actual = decoded.Telemetry.ToDictionary(kv => kv.Key, kv => Normalise(kv.Value));
        actual.Should().BeEquivalentTo(Expected(frame, advertisement), frame.GetRawText());
        decoded.Capabilities.Should().HaveCount(actual.Count);
    }

    private static Dictionary<string, object> Expected(JsonElement frame, BluetoothAdvertisement advertisement)
    {
        var expected = new Dictionary<string, object>();
        var model = frame.GetProperty("model").GetString();
        if (model is null || !SensorModels.Contains(model) || !ServiceUuids.Any(advertisement.ServiceData.ContainsKey))
        {
            return expected;
        }

        var recorded = frame.GetProperty("readings");
        foreach (var (key, reeveKey) in Readings)
        {
            if (!recorded.TryGetProperty(key, out var value)) continue;
            switch (value.ValueKind)
            {
                case JsonValueKind.Number:
                    expected[reeveKey] = value.GetDouble();
                    break;
                case JsonValueKind.True or JsonValueKind.False:
                    expected[reeveKey] = value.GetBoolean();
                    break;
            }
        }

        return expected;
    }

    private static object Normalise(object value) => value is bool ? value : Convert.ToDouble(value);

    private static BluetoothAdvertisement ToAdvertisement(JsonElement frame) => new(
        "AA:BB:CC:DD:EE:FF",
        null,
        -60,
        frame.GetProperty("manufacturerData").EnumerateObject()
            .ToDictionary(p => ushort.Parse(p.Name), p => Convert.FromHexString(p.Value.GetString()!)),
        frame.GetProperty("serviceData").EnumerateObject()
            .ToDictionary(p => p.Name, p => Convert.FromHexString(p.Value.GetString()!)),
        DateTimeOffset.UnixEpoch);
}
