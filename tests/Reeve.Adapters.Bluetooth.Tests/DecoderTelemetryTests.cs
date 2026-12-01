using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Xunit;

namespace Reeve.Adapters.Bluetooth.Tests;

public class DecoderTelemetryTests
{
    [Fact]
    public void Decoder_telemetry_of_every_width_is_published_as_the_decoder_reported_it()
    {
        var state = new DeviceStateMessage("A4:C1:38:00:00:01", new Dictionary<string, object>
        {
            ["temperature"] = 21.5,
            ["humidity"] = 48.5f,
            ["battery"] = (byte)93,
            ["rssi"] = (short)-60,
            ["conductivity"] = (ushort)300,
            ["illuminance"] = 1200u,
            ["counter"] = 7UL,
            ["online"] = true,
            ["model"] = "LYWSD03MMC",
        });

        var frame = SessionProtocol.Serialize(SessionProtocol.CreateData(state));
        var telemetry = SessionProtocol.TryReadPayload<DeviceStateMessage>(SessionProtocol.Parse(frame).Envelope!).Payload!.Telemetry;

        telemetry.ToDictionary(kv => kv.Key, kv => kv.Value.ToString()).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["temperature"] = "21.5",
            ["humidity"] = "48.5",
            ["battery"] = "93",
            ["rssi"] = "-60",
            ["conductivity"] = "300",
            ["illuminance"] = "1200",
            ["counter"] = "7",
            ["online"] = "True",
            ["model"] = "LYWSD03MMC",
        });
    }
}
