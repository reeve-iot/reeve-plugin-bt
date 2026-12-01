using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Xunit;

namespace Reeve.Adapters.Bluetooth.Tests;

public class ProtocolValuesTests
{
    private static Dictionary<string, object> DecoderTelemetry() => new()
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

    [Fact]
    public void Narrow_integer_telemetry_does_not_serialise_without_the_reflection_fallback()
    {
        var state = new DeviceStateMessage("A4:C1:38:00:00:01", DecoderTelemetry());

        FluentActions.Invoking(() => SessionProtocol.CreateData(state)).Should().Throw<NotSupportedException>(
            "this is what the Native AOT adapter would do with a raw decoder value; if it stops throwing, the test " +
            "project no longer mirrors the shipped binary");
    }

    [Fact]
    public void Normalised_telemetry_serialises_and_keeps_every_value()
    {
        var normalised = ProtocolValues.Normalize(DecoderTelemetry());
        var state = new DeviceStateMessage("A4:C1:38:00:00:01", normalised);

        FluentActions.Invoking(() => SessionProtocol.CreateData(state)).Should().NotThrow();
        normalised.Select(kv => (kv.Key, kv.Value)).Should().Equal(
            ("temperature", (object)21.5),
            ("humidity", 48.0),
            ("battery", 93),
            ("rssi", -60),
            ("conductivity", 300),
            ("illuminance", 1200L),
            ("counter", 7L),
            ("online", true),
            ("model", "LYWSD03MMC"));
    }
}
