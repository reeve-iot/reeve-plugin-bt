using System.Text.Json;
using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Xunit;

namespace Reeve.Adapters.Bluetooth.Tests;

public class DecoderTelemetrySerialisationTests
{
    [Fact]
    public void Raw_decoder_telemetry_serialises_without_the_reflection_fallback_and_keeps_every_value()
    {
        var telemetry = new Dictionary<string, object>
        {
            ["temperature"] = 21.5,
            ["humidity"] = 48.0f,
            ["battery"] = (byte)93,
            ["rssi"] = (short)-60,
            ["conductivity"] = (ushort)300,
            ["illuminance"] = 1200u,
            ["counter"] = 7UL,
            ["online"] = true,
            ["model"] = "LYWSD03MMC",
        };
        var state = new DeviceStateMessage("A4:C1:38:00:00:01", telemetry);

        var json = SessionProtocol.Serialize(SessionProtocol.CreateData(state));

        using var document = JsonDocument.Parse(json);
        var wire = document.RootElement.GetProperty("payload").GetProperty("telemetry");
        wire.GetProperty("temperature").GetDouble().Should().Be(21.5);
        wire.GetProperty("humidity").GetDouble().Should().Be(48.0);
        wire.GetProperty("battery").GetInt32().Should().Be(93);
        wire.GetProperty("rssi").GetInt32().Should().Be(-60);
        wire.GetProperty("conductivity").GetInt32().Should().Be(300);
        wire.GetProperty("illuminance").GetInt64().Should().Be(1200);
        wire.GetProperty("counter").GetInt64().Should().Be(7);
        wire.GetProperty("online").GetBoolean().Should().BeTrue();
        wire.GetProperty("model").GetString().Should().Be("LYWSD03MMC");
    }
}
