using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Bluetooth;
using Xunit;

namespace Reeve.Plugins.Bluetooth.Tests;

public class BluetoothStateParserTests
{
    [Fact]
    public void UnknownDevice_ParserReturnsNull_SoTheCallerFallsBackToRaw()
    {
        const string rawState = """{"state":"active","rssi":-72}""";

        var unknown = new DiscoveredUnknownDevice(
            SourceId: "DD:EE:FF:00:11:22",
            FriendlyName: "SwitchBot Bot",
            SourceTopic: null);

        var result = BluetoothStateParser.Parse(
            unknown,
            Guid.NewGuid(),
            "DD:EE:FF:00:11:22",
            "SwitchBot Bot",
            rawState,
            online: true,
            lastUpdateUtc: null);

        result.Should().BeNull(
            "DiscoveredUnknownDevice has no canonical shape in Bluetooth — the parser must return null");
    }

    [Fact]
    public void SensorDevice_Parse_ProducesCanonicalSensor_WithNumericReadings()
    {
        var sensor = new DiscoveredSensorDevice(
            SourceId: "AA:BB:CC:DD:EE:FF",
            FriendlyName: "LYWSD03MMC",
            SourceTopic: null,
            Temperature: new DiscoveredNumericFeature("temperature", "Temperature", false, Unit: "°C"),
            Humidity: new DiscoveredNumericFeature("humidity", "Humidity", false, Unit: "%"));

        const string rawState = """{"temperature":21.5,"humidity":48.0,"__adapterPubKey":"deadbeef"}""";

        var result = BluetoothStateParser.Parse(
            sensor,
            Guid.NewGuid(),
            "AA:BB:CC:DD:EE:FF",
            "LYWSD03MMC",
            rawState,
            online: true,
            lastUpdateUtc: null);

        var canonical = result.Should().BeOfType<Reeve.Contracts.Devices.Canonical.SensorDevice>().Subject;
        canonical.Temperature.Should().Be(21.5);
        canonical.Humidity.Should().Be(48.0);
    }
}
