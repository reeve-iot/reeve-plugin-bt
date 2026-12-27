using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.Bluetooth.Tests;

public class BluetoothTelemetryIngestorTests
{
    private const string Mac = "AA:BB:CC:DD:EE:FF";

    [Fact]
    public async Task IngestDeviceState_ResolvesPerDeviceAttributes()
    {
        var (plugin, sink) = await NewPluginAsync();

        await plugin.IngestDiscoveredDeviceAsync(DiscoveryWithMetadata(Mac, "LYWSD03MMC", "Temperature", "Humidity"));

        await plugin.IngestDeviceStateAsync(State(Mac, ("temperature", 21.5), ("humidity", 48.0)));

        var (sourceId, canonical, _) = sink.TypedStates.Should().ContainSingle().Subject;
        sourceId.Should().Be(Mac);
        var sensor = canonical.Should().BeOfType<SensorDevice>().Subject;
        sensor.Temperature.Should().Be(21.5);
        sensor.Humidity.Should().Be(48.0);
    }

    [Fact]
    public async Task AdapterPubKey_FlowsVerbatimThroughIngestor_IntoTheParse_AndIsLearned()
    {
        var (plugin, sink) = await NewPluginAsync();
        var adapterKey = new AdapterSecretEncryptor().PublicKeyHex;

        await plugin.IngestDiscoveredDeviceAsync(DiscoveryWithMetadata(Mac, "LYWSD03MMC", "Temperature", "Humidity"));

        await plugin.IngestDeviceStateAsync(State(Mac,
            ("temperature", 21.5),
            ("humidity", 48.0),
            (BluetoothPlugin.AdapterPublicKeyStateKey, adapterKey)));

        var (_, canonical, raw) = sink.TypedStates.Should().ContainSingle().Subject;
        var sensor = canonical.Should().BeOfType<SensorDevice>().Subject;
        sensor.Temperature.Should().Be(21.5);

        raw.Should().NotBeNull();
        using (var doc = JsonDocument.Parse(raw!))
        {
            doc.RootElement.TryGetProperty(BluetoothPlugin.AdapterPublicKeyStateKey, out var pk).Should().BeTrue();
            pk.GetString().Should().Be(adapterKey);
        }

        plugin.OnlineAdapterCount().Should().Be(1);
    }

    [Fact]
    public async Task DiscoveryWithMetadata_ProducesSensorWithItsFeatures()
    {
        var (plugin, sink) = await NewPluginAsync();

        var discovery = DiscoveryWithMetadata(Mac, "MI-Light-Sensor",
            "Temperature", "Humidity", "Illuminance", "Battery");
        await plugin.IngestDiscoveredDeviceAsync(discovery);

        var discovered = sink.Discovered.Should().ContainSingle().Subject
            .Should().BeOfType<DiscoveredSensorDevice>().Subject;
        discovered.Illuminance.Should().NotBeNull("full-fidelity discovery wires illuminance");
        discovered.BatteryLevel.Should().NotBeNull("full-fidelity discovery wires battery");

        await plugin.IngestDeviceStateAsync(State(Mac,
            ("temperature", 19.0), ("humidity", 55.0), ("illuminance", 123), ("battery", 88)));

        var sensor = sink.TypedStates.Should().ContainSingle().Subject.State
            .Should().BeOfType<SensorDevice>().Subject;
        sensor.Temperature.Should().Be(19.0);
        sensor.Humidity.Should().Be(55.0);
        sensor.Illuminance.Should().Be(123);
        sensor.BatteryLevel.Should().Be(88);
    }

    [Fact]
    public async Task DiscoveryWithoutVendorMetadata_IsNotClassified_UntilAStateFrameDecodes()
    {
        var (plugin, sink) = await NewPluginAsync();

        await plugin.IngestDiscoveredDeviceAsync(DiscoveryNoMetadata(Mac, "Sensor-A",
            "Temperature", "Humidity", "Illuminance", "Battery"));
        sink.Discovered.Should().BeEmpty("a discovery frame without the vendor metadata does not classify a device");

        await plugin.IngestDeviceStateAsync(State(Mac, ("temperature", 20.0), ("humidity", 50.0)));
        sink.Discovered.Should().ContainSingle().Which.Should().BeOfType<DiscoveredSensorDevice>();
    }

    [Fact]
    public async Task UnclassifiedBleDevice_IsNotEmittedAsDevice_UntilItHasAConcreteType()
    {
        var (plugin, sink) = await NewPluginAsync();

        await plugin.IngestDiscoveredDeviceAsync(DiscoveryNoMetadata(Mac, "Some Beacon"));
        sink.Discovered.Should().BeEmpty("an unclassified (Unknown) BLE device must not be surfaced as a device");

        await plugin.IngestDiscoveredDeviceAsync(DiscoveryWithMetadata(Mac, "LYWSD03MMC", "Temperature", "Humidity"));
        sink.Discovered.Should().ContainSingle().Which.Should().BeOfType<DiscoveredSensorDevice>();
    }

    [Fact]
    public async Task StateFrameForUnknownDevice_WithSensorTelemetry_PromotesToTypedSensor_AndEmitsDiscovery()
    {
        var (plugin, sink) = await NewPluginAsync();

        await plugin.IngestDiscoveredDeviceAsync(DiscoveryNoMetadata(Mac, "Some Beacon"));
        sink.Discovered.Should().BeEmpty("an Unknown device is not surfaced");

        await plugin.IngestDeviceStateAsync(State(Mac,
            ("temperature", 27.7), ("humidity", 59.8), ("battery", 100)));

        var discovered = sink.Discovered.Should().ContainSingle("the state frame must promote the Unknown device")
            .Subject.Should().BeOfType<DiscoveredSensorDevice>().Subject;
        discovered.SourceId.Should().Be(Mac);
        discovered.Temperature.Should().NotBeNull();
        discovered.Humidity.Should().NotBeNull();
        discovered.BatteryLevel.Should().NotBeNull();

        var sensor = sink.TypedStates.Should().ContainSingle().Subject.State.Should().BeOfType<SensorDevice>().Subject;
        sensor.Temperature.Should().Be(27.7);
        sensor.Humidity.Should().Be(59.8);
        sensor.BatteryLevel.Should().Be(100);
    }

    [Fact]
    public async Task StateFrameForUnknownDevice_WithNoSensorTelemetry_StaysUnknown_AndReachesNoHostPath()
    {
        var (plugin, sink) = await NewPluginAsync();

        await plugin.IngestDiscoveredDeviceAsync(DiscoveryNoMetadata(Mac, "Some Beacon"));

        await plugin.IngestDeviceStateAsync(State(Mac, ("rssi", -80)));

        sink.Discovered.Should().BeEmpty("a state frame without sensor telemetry must not promote an Unknown device");
        sink.TypedStates.Should().BeEmpty();
        sink.RawStates.Should().BeEmpty();
    }

    [Fact]
    public async Task StateForADeviceThisPluginHasNotSeen_StillReachesTheHost()
    {
        var (plugin, sink) = await NewPluginAsync();

        await plugin.IngestDeviceStateAsync(State(Mac, ("rssi", -80)));

        sink.RawStates.Should().ContainSingle().Which.SourceId.Should().Be(Mac);
    }

    [Theory]
    [InlineData("Temperature")]
    [InlineData("IBeacon")]
    public async Task OfflineEntry_ForATypedDevice_ReportsUnavailable_AndNoState(string capability)
    {
        var (plugin, sink) = await NewPluginAsync();
        await plugin.IngestDiscoveredDeviceAsync(DiscoveryWithMetadata(Mac, "LYWSD03MMC", capability));

        await plugin.IngestDeviceStateAsync(State(Mac, ("online", false)));

        sink.AvailabilityChanges.Should().ContainSingle().Which.Should().Be((Mac, false));
        sink.TypedStates.Should().BeEmpty("an offline entry must not lift the host's offline mark with an Online state");
        sink.RawStates.Should().BeEmpty();
    }

    [Fact]
    public async Task OfflineEntry_ForAnUnclassifiedDevice_ReportsNothing()
    {
        var (plugin, sink) = await NewPluginAsync();
        await plugin.IngestDiscoveredDeviceAsync(DiscoveryNoMetadata(Mac, "Some Beacon"));

        await plugin.IngestDeviceStateAsync(State(Mac, ("online", false)));

        sink.AvailabilityChanges.Should().BeEmpty("the host was never told of an unclassified device");
        sink.TypedStates.Should().BeEmpty();
        sink.RawStates.Should().BeEmpty();
    }

    [Fact]
    public async Task OfflineEntry_ForADeviceThisPluginHasNotSeen_ReportsUnavailable_AndNoState()
    {
        var (plugin, sink) = await NewPluginAsync();

        await plugin.IngestDeviceStateAsync(State(Mac, ("online", false)));

        sink.AvailabilityChanges.Should().ContainSingle().Which.Should().Be((Mac, false));
        sink.RawStates.Should().BeEmpty();
        sink.TypedStates.Should().BeEmpty();
    }

    [Fact]
    public async Task OnlineTrueEntry_StillReportsState_AndNoAvailabilityChange()
    {
        var (plugin, sink) = await NewPluginAsync();
        await plugin.IngestDiscoveredDeviceAsync(DiscoveryWithMetadata(Mac, "LYWSD03MMC", "Temperature", "Humidity"));

        await plugin.IngestDeviceStateAsync(State(Mac, ("online", true), ("temperature", 21.5), ("humidity", 48.0)));

        sink.TypedStates.Should().ContainSingle().Which.State.Should().BeOfType<SensorDevice>()
            .Which.Temperature.Should().Be(21.5);
        sink.AvailabilityChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task StateOfASensorAwaitingItsBindkey_TeachesTheAdapterKey_WithoutReachingTheHost()
    {
        var (plugin, sink) = await NewPluginAsync();
        var adapterKey = new AdapterSecretEncryptor().PublicKeyHex;

        await plugin.IngestDeviceStateAsync(State(Mac, (BluetoothPlugin.AdapterPublicKeyStateKey, adapterKey)));
        var dispatch = await plugin.NotifyBindkeyUpdatedAsync(Mac, new string('a', 32), CancellationToken.None);

        sink.RawStates.Should().BeEmpty();
        sink.TypedStates.Should().BeEmpty();
        plugin.DiscoveredDevices.Should().ContainKey(Mac, "the operator picks the sensor from this list to give it a key");
        dispatch.Outcome.Should().Be(BluetoothBindkeyDispatchOutcome.Delivered);
    }

    [Fact]
    public async Task ReannouncedSensor_WithFewerReadings_KeepsEverySlotAnnouncedBefore()
    {
        var (plugin, sink) = await NewPluginAsync();

        await plugin.IngestDiscoveredDeviceAsync(DiscoveryWithMetadata(Mac, "LYWSD03MMC", "Temperature", "Humidity", "Battery"));
        await plugin.IngestDiscoveredDeviceAsync(DiscoveryWithMetadata(Mac, "LYWSD03MMC", "Temperature"));

        var announced = sink.Discovered.Last().Should().BeOfType<DiscoveredSensorDevice>().Subject;
        announced.Temperature.Should().NotBeNull();
        announced.Humidity.Should().NotBeNull();
        announced.BatteryLevel.Should().NotBeNull();

        await plugin.IngestDeviceStateAsync(State(Mac, ("temperature", 21.0), ("humidity", 50.0)));
        sink.TypedStates.Should().ContainSingle().Which.State.Should().BeOfType<SensorDevice>()
            .Which.Humidity.Should().Be(50.0);
    }

    [Fact]
    public async Task ContactSensor_ReportsContactMotionAndBattery()
    {
        var (plugin, sink) = await NewPluginAsync();

        await plugin.IngestDiscoveredDeviceAsync(DiscoveryWithMetadata(Mac, "SwitchBot Contact Sensor", "Motion", "Contact", "Battery"));
        await plugin.IngestDeviceStateAsync(State(Mac, ("motion", true), ("contact", false), ("battery", 95)));

        var discovered = sink.Discovered.Should().ContainSingle().Subject.Should().BeOfType<DiscoveredSensorDevice>().Subject;
        discovered.ContactOpen.Should().NotBeNull();
        discovered.MotionDetected.Should().NotBeNull();
        discovered.Temperature.Should().BeNull();
        var sensor = sink.TypedStates.Should().ContainSingle().Subject.State.Should().BeOfType<SensorDevice>().Subject;
        sensor.ContactOpen.Should().BeFalse();
        sensor.MotionDetected.Should().BeTrue();
        sensor.BatteryLevel.Should().Be(95);
    }

    [Fact]
    public async Task LeakDetector_ReportsLeakTamperAndLowBattery()
    {
        var (plugin, sink) = await NewPluginAsync();

        await plugin.IngestDiscoveredDeviceAsync(DiscoveryWithMetadata(Mac, "SwitchBot Water Leak Detector", "Leak", "Tamper", "Battery", "BatteryLow"));
        await plugin.IngestDeviceStateAsync(State(Mac, ("leak", true), ("tamper", false), ("battery", 9), ("battery_low", true)));

        var sensor = sink.TypedStates.Should().ContainSingle().Subject.State.Should().BeOfType<SensorDevice>().Subject;
        sensor.LeakDetected.Should().BeTrue();
        sensor.TamperDetected.Should().BeFalse();
        sensor.BatteryLow.Should().BeTrue();
        sensor.BatteryLevel.Should().Be(9);
    }

    [Fact]
    public async Task Co2Meter_ReportsCarbonDioxide()
    {
        var (plugin, sink) = await NewPluginAsync();

        await plugin.IngestDiscoveredDeviceAsync(DiscoveryWithMetadata(Mac, "SwitchBot Meter Pro CO2", "Temperature", "Humidity", "Co2"));
        await plugin.IngestDeviceStateAsync(State(Mac, ("temperature", 27.7), ("humidity", 36.0), ("co2", 725)));

        sink.Discovered.Should().ContainSingle().Subject.Should().BeOfType<DiscoveredSensorDevice>().Which.Co2!.Unit.Should().Be("ppm");
        sink.TypedStates.Should().ContainSingle().Subject.State.Should().BeOfType<SensorDevice>().Which.Co2.Should().Be(725);
    }

    [Fact]
    public async Task StateFrameWithOnlyBinaryReadings_ClassifiesTheDevice()
    {
        var (plugin, sink) = await NewPluginAsync();

        await plugin.IngestDeviceStateAsync(State(Mac, ("leak", false), ("tamper", false)));

        var discovered = sink.Discovered.Should().ContainSingle().Subject.Should().BeOfType<DiscoveredSensorDevice>().Subject;
        discovered.LeakDetected.Should().NotBeNull();
        discovered.TamperDetected.Should().NotBeNull();
        sink.TypedStates.Should().ContainSingle().Subject.State.Should().BeOfType<SensorDevice>().Which.LeakDetected.Should().BeFalse();
    }

    [Fact]
    public async Task ReannouncedBinarySensor_WithFewerReadings_KeepsEverySlotAnnouncedBefore()
    {
        var (plugin, sink) = await NewPluginAsync();

        await plugin.IngestDiscoveredDeviceAsync(DiscoveryWithMetadata(Mac, "SwitchBot Contact Sensor", "Motion", "Contact", "Battery"));
        await plugin.IngestDiscoveredDeviceAsync(DiscoveryWithMetadata(Mac, "SwitchBot Contact Sensor", "Battery"));

        var announced = sink.Discovered.Last().Should().BeOfType<DiscoveredSensorDevice>().Subject;
        announced.ContactOpen.Should().NotBeNull();
        announced.MotionDetected.Should().NotBeNull();
    }

    [Fact]
    public async Task Beacon_IsASensorThatReportsPresence_WithItsIdentityAndDistanceAsVendorProperties()
    {
        var (plugin, sink) = await NewPluginAsync();

        await plugin.IngestDiscoveredDeviceAsync(DiscoveryWithMetadata(Mac, "Keys", "IBeacon"));
        await plugin.IngestDeviceStateAsync(BeaconState(distance: 2));

        var discovered = sink.Discovered.Should().ContainSingle().Subject.Should().BeOfType<DiscoveredSensorDevice>().Subject;
        discovered.PresenceDetected.Should().NotBeNull();
        discovered.UnmappedProperties!.Select(p => p.Key).Should()
            .BeEquivalentTo(["ibeacon_uuid", "ibeacon_major", "ibeacon_minor", "measured_power", "distance"]);
        var sensor = sink.TypedStates.Should().ContainSingle().Subject.State.Should().BeOfType<SensorDevice>().Subject;
        sensor.PresenceDetected.Should().BeTrue();
        var properties = sensor.UnmappedProperties!.ToDictionary(p => p.Key);
        properties["ibeacon_uuid"].CurrentValue.Should().Be("e2c56db5-dffb-48d2-b060-d0f5a71096e0");
        properties["ibeacon_major"].CurrentValue.Should().Be("258");
        properties["distance"].CurrentValue.Should().Be("2");
        properties["distance"].ValueType.Should().Be(UnmappedPropertyValueType.Number);
        properties["distance"].Unit.Should().Be("m");
    }

    [Fact]
    public async Task BeaconStateFrame_WithoutADiscovery_ClassifiesTheBeacon()
    {
        var (plugin, sink) = await NewPluginAsync();

        await plugin.IngestDeviceStateAsync(BeaconState(distance: 2));

        sink.Discovered.Should().ContainSingle().Subject.Should().BeOfType<DiscoveredSensorDevice>()
            .Which.PresenceDetected.Should().NotBeNull();
        sink.TypedStates.Should().ContainSingle().Subject.State.Should().BeOfType<SensorDevice>()
            .Which.PresenceDetected.Should().BeTrue();
    }

    [Fact]
    public async Task AbsentBeacon_ReportsAState_AndNoAvailability_BecauseAStateImpliesOnline()
    {
        var (plugin, sink) = await NewPluginAsync();
        await plugin.IngestDiscoveredDeviceAsync(DiscoveryWithMetadata(Mac, "Keys", "IBeacon"));
        await plugin.IngestDeviceStateAsync(BeaconState(distance: 2));

        await plugin.IngestDeviceStateAsync(State(Mac, ("presence", false), ("ibeacon_major", 258)));

        var away = sink.TypedStates.Should().HaveCount(2).And.Subject.Last().State.Should().BeOfType<SensorDevice>().Subject;
        away.PresenceDetected.Should().BeFalse();
        var properties = away.UnmappedProperties!.ToDictionary(p => p.Key);
        properties["ibeacon_major"].CurrentValue.Should().Be("258");
        properties["distance"].CurrentValue.Should().BeNull("a tag that is not here has no distance");
        sink.AvailabilityChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task AbsentSensorThatIsAlsoABeacon_KeepsItsLastReading()
    {
        var (plugin, sink) = await NewPluginAsync();
        await plugin.IngestDiscoveredDeviceAsync(DiscoveryWithMetadata(Mac, "BTHome Device", "Temperature", "IBeacon"));

        await plugin.IngestDeviceStateAsync(State(Mac, ("presence", false), ("temperature", 21.5)));

        var away = sink.TypedStates.Should().ContainSingle().Subject.State.Should().BeOfType<SensorDevice>().Subject;
        away.PresenceDetected.Should().BeFalse();
        away.Temperature.Should().Be(21.5);
    }

    [Fact]
    public async Task AbsentBeacon_ThisPluginHasNotSeen_IsClassified_AndReportedAbsent()
    {
        var (plugin, sink) = await NewPluginAsync();

        await plugin.IngestDeviceStateAsync(State(Mac, ("presence", false)));

        sink.Discovered.Should().ContainSingle().Subject.Should().BeOfType<DiscoveredSensorDevice>()
            .Which.PresenceDetected.Should().NotBeNull();
        sink.TypedStates.Should().ContainSingle().Subject.State.Should().BeOfType<SensorDevice>()
            .Which.PresenceDetected.Should().BeFalse();
    }

    [Fact]
    public async Task ReannouncedBeacon_KeepsItsVendorProperties()
    {
        var (plugin, sink) = await NewPluginAsync();

        await plugin.IngestDiscoveredDeviceAsync(DiscoveryWithMetadata(Mac, "Keys", "IBeacon"));
        await plugin.IngestDiscoveredDeviceAsync(DiscoveryWithMetadata(Mac, "Keys", "Battery"));

        var announced = sink.Discovered.Last().Should().BeOfType<DiscoveredSensorDevice>().Subject;
        announced.PresenceDetected.Should().NotBeNull();
        announced.UnmappedProperties.Should().HaveCount(5);
    }

    private static DeviceStateMessage BeaconState(int distance) => State(Mac,
        ("presence", true),
        ("ibeacon_uuid", "e2c56db5-dffb-48d2-b060-d0f5a71096e0"),
        ("ibeacon_major", 258),
        ("ibeacon_minor", 65534),
        ("measured_power", -59),
        ("distance", distance));

    private static async Task<(BluetoothPlugin Plugin, RecordingDeviceEventSink Sink)> NewPluginAsync()
    {
        var host = new BluetoothTestHostServices();
        var sink = new RecordingDeviceEventSink();
        host.DeviceEvents = sink;

        host.With<IWorkloadCommandSender>(new FakeWorkloadCommandSender());

        var plugin = new BluetoothPlugin(Guid.NewGuid(), host);
        await plugin.StartAsync(CancellationToken.None);
        return (plugin, sink);
    }

    private static DiscoveredDeviceMessage DiscoveryWithMetadata(string mac, string friendlyName, params string[] capabilities)
    {
        var payload = JsonSerializer.SerializeToElement(new { capabilities, telemetryKeys = capabilities.Select(c => c.ToLowerInvariant()) });
        return new DiscoveredDeviceMessage(mac, "Xiaomi", FriendlyName: friendlyName, Capabilities: capabilities,
            Metadata: new Dictionary<string, object> { [BluetoothPlugin.BleDiscoveryMetadataKey] = payload });
    }

    private static DiscoveredDeviceMessage DiscoveryNoMetadata(string mac, string friendlyName, params string[] capabilities) =>
        new(mac, "Xiaomi", FriendlyName: friendlyName, Capabilities: capabilities);

    private static DeviceStateMessage State(string mac, params (string Key, object Value)[] telemetry)
    {
        var dict = new Dictionary<string, object>();
        foreach (var (k, v) in telemetry) dict[k] = v;
        return new DeviceStateMessage(mac, dict, Timestamp: DateTimeOffset.UtcNow);
    }
}

internal sealed class RecordingDeviceEventSink : IDeviceEventSink
{
    public List<TypedDiscoveredDevice> Discovered { get; } = new();
    public List<(string SourceId, CanonicalDevice State, string? Raw)> TypedStates { get; } = new();
    public List<(string SourceId, string Raw)> RawStates { get; } = new();

    public Task DeviceDiscoveredAsync(TypedDiscoveredDevice device, CancellationToken cancellationToken)
    {
        Discovered.Add(device);
        return Task.CompletedTask;
    }

    public Task DeviceRemovedAsync(string deviceSourceId, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task DeviceStateChangedAsync(string deviceSourceId, string stateJson, CancellationToken cancellationToken)
    {
        RawStates.Add((deviceSourceId, stateJson));
        return Task.CompletedTask;
    }

    public Task DeviceStateChangedAsync(string deviceSourceId, CanonicalDevice state, string? rawVendorPayload, CancellationToken cancellationToken)
    {
        TypedStates.Add((deviceSourceId, state, rawVendorPayload));
        return Task.CompletedTask;
    }

    public List<(string SourceId, bool Online)> AvailabilityChanges { get; } = new();

    public Task DeviceAvailabilityChangedAsync(string deviceSourceId, bool online, CancellationToken cancellationToken)
    {
        AvailabilityChanges.Add((deviceSourceId, online));
        return Task.CompletedTask;
    }
}
