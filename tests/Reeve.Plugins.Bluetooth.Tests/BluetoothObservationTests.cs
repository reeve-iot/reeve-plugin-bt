using System.Security.Cryptography;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.Bluetooth.Tests;

public sealed class BluetoothObservationTests
{
    private const string Mac = "AA:BB:CC:DD:EE:01";
    private const string PubKey = "1122334455667788990011223344556677889900112233445566778899001122";
    private const string Bindkey = "00112233445566778899aabbccddeeff";

    [Fact]
    public async Task Observing_A_State_Frame_Learns_The_Adapter_And_Device_But_Emits_Nothing()
    {
        var (plugin, sink, _, _) = await NewPluginAsync();

        await plugin.ObserveAsync(StateObservation(plugin, Mac, PubKey), CancellationToken.None);

        plugin.OnlineAdapterCount().Should().Be(1, "a replica that watched the frame knows the adapter too");
        plugin.DiscoveredDevices.Values.Should().ContainSingle(d => d.SourceId == Mac);
        sink.Discovered.Should().BeEmpty("only the replica holding the session announces devices");
        sink.TypedStates.Should().BeEmpty();
        sink.RawStates.Should().BeEmpty();
    }

    [Fact]
    public async Task Observing_A_State_Frame_Never_Replays_A_Pending_Bindkey()
    {
        var (plugin, _, commands, storage) = await NewPluginAsync();
        await plugin.PersistBindkeyAsync(Mac, "00112233445566778899aabbccddeeff", CancellationToken.None);
        await plugin.NotifyBindkeyUpdatedAsync(Mac, "00112233445566778899aabbccddeeff", CancellationToken.None);
        var sentBefore = commands.Sent.Count;
        var keysBefore = storage.Keys.ToArray();

        await plugin.ObserveAsync(StateObservation(plugin, Mac, PubKey), CancellationToken.None);

        commands.Sent.Should().HaveCount(sentBefore, "the replay belongs to the replica that holds the session");
        storage.Keys.Should().BeEquivalentTo(keysBefore, "an observer writes and deletes nothing");
    }

    [Fact]
    public async Task Observing_A_Discovery_Frame_Classifies_It_And_Announces_Nothing()
    {
        var (plugin, sink, _, _) = await NewPluginAsync();

        await plugin.ObserveAsync(DiscoveryObservation(plugin, Mac, "Sensor", "Temperature"), CancellationToken.None);

        var classified = plugin.DiscoveredDevices.Values.Should().ContainSingle(d => d.SourceId == Mac).Subject;
        classified.Should().NotBeOfType<DiscoveredUnknownDevice>("the frame carried a decodable advertisement");
        sink.Discovered.Should().BeEmpty();
    }

    [Fact]
    public async Task An_Observer_Stamps_Freshness_From_When_A_Backend_Learned_Of_The_Frame()
    {
        var (plugin, _, _, _) = await NewPluginAsync();
        var stale = DateTimeOffset.UtcNow - TimeSpan.FromHours(1);

        await plugin.ObserveAsync(StateObservation(plugin, Mac, PubKey, receivedAt: stale), CancellationToken.None);

        plugin.OnlineAdapterCount().Should().Be(0,
            "an hour-old frame proves nothing about now, and two replicas must agree on which adapters are online");
    }

    [Fact]
    public async Task A_Repeated_Or_Older_Frame_Never_Drags_An_Adapter_Backwards_Into_Looking_Offline()
    {
        var (plugin, _, _, _) = await NewPluginAsync();
        await plugin.ObserveAsync(StateObservation(plugin, Mac, PubKey), CancellationToken.None);
        plugin.OnlineAdapterCount().Should().Be(1);

        var old = DateTimeOffset.UtcNow - TimeSpan.FromHours(1);
        await plugin.ObserveAsync(StateObservation(plugin, Mac, PubKey, receivedAt: old), CancellationToken.None);

        plugin.OnlineAdapterCount().Should().Be(1,
            "an adapter seen a moment ago does not stop being online because an older frame arrived after it");
    }

    [Fact]
    public async Task A_Frame_This_Plugin_Cannot_Read_Is_Left_To_The_Host_To_Turn_Into_A_Gap()
    {
        var (plugin, _, _, _) = await NewPluginAsync();
        var unreadable = Observation(plugin, SessionDataKinds.State, "{\"externalId\":", null);

        var observing = async () => await plugin.ObserveAsync(unreadable, CancellationToken.None);

        await observing.Should().ThrowAsync<JsonException>(
            "swallowing it would leave this replica short with nobody aware of it");
    }

    [Fact]
    public async Task Observing_A_Snapshot_Applies_Every_Device_And_State_It_Carries()
    {
        var (plugin, sink, _, _) = await NewPluginAsync();

        await plugin.ObserveAsync(SnapshotObservation(plugin, Mac, PubKey, "Sensor"), CancellationToken.None);

        plugin.OnlineAdapterCount().Should().Be(1);
        plugin.DiscoveredDevices.Values.Should().ContainSingle(d => d.SourceId == Mac);
        sink.Discovered.Should().BeEmpty();
    }

    [Fact]
    public async Task A_Replica_Restored_From_A_Checkpoint_Dispatches_A_Bindkey_Without_Waiting_For_A_Frame()
    {
        var (owner, _, _, _) = await NewPluginAsync();
        await owner.ObserveAsync(DiscoveryObservation(owner, Mac, "Sensor", "Temperature"), CancellationToken.None);
        await owner.ObserveAsync(StateObservation(owner, Mac, PubKey), CancellationToken.None);
        var checkpoint = await owner.CreateCheckpointAsync(InstanceOf(owner), CancellationToken.None);
        checkpoint.Should().NotBeNull();

        var (replica, _, commands, _) = await NewPluginAsync();
        await replica.RestoreCheckpointAsync(InstanceOf(replica), checkpoint!.Json, CancellationToken.None);

        var restored = replica.DiscoveredDevices.Values.Should().ContainSingle(d => d.SourceId == Mac).Subject;
        restored.Should().BeOfType(owner.DiscoveredDevices.Values.Single(d => d.SourceId == Mac).GetType(),
            "a picker that came back untyped would route every state frame down the raw path");
        var result = await replica.NotifyBindkeyUpdatedAsync(Mac, "00112233445566778899aabbccddeeff", CancellationToken.None);
        result.Outcome.Should().NotBe(BluetoothBindkeyDispatchOutcome.AdapterKeyUnknown,
            "the adapter key is the half of the state a picker alone would leave broken");
        commands.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task A_Beacon_Restored_From_A_Checkpoint_Keeps_Its_Presence_And_Vendor_Properties()
    {
        var (owner, _, _, _) = await NewPluginAsync();
        await owner.ObserveAsync(DiscoveryObservation(owner, Mac, "Keys", "IBeacon"), CancellationToken.None);
        var checkpoint = await owner.CreateCheckpointAsync(InstanceOf(owner), CancellationToken.None);

        var (replica, _, _, _) = await NewPluginAsync();
        await replica.RestoreCheckpointAsync(InstanceOf(replica), checkpoint!.Json, CancellationToken.None);

        var restored = replica.DiscoveredDevices[Mac].Should().BeOfType<DiscoveredSensorDevice>().Subject;
        restored.PresenceDetected.Should().NotBeNull();
        restored.UnmappedProperties!.Select(p => p.Key).Should().Contain(["ibeacon_uuid", "distance"]);
    }

    [Fact]
    public async Task A_Checkpoint_Written_By_The_Released_Plugin_Restores_And_Is_Written_Back_Only_With_The_New_Null_Sensor_Fields()
    {
        var (replica, _, commands, _) = await NewPluginAsync();

        await replica.RestoreCheckpointAsync(InstanceOf(replica), ReleasedCheckpointJson, CancellationToken.None);

        replica.DiscoveredDevices.Values.Should().ContainSingle(d => d.SourceId == Mac)
            .Which.Should().BeOfType<DiscoveredSensorDevice>();
        var result = await replica.NotifyBindkeyUpdatedAsync(Mac, "00112233445566778899aabbccddeeff", CancellationToken.None);
        result.Outcome.Should().NotBe(BluetoothBindkeyDispatchOutcome.AdapterKeyUnknown);
        commands.Sent.Should().ContainSingle();
        var rewritten = await replica.CreateCheckpointAsync(InstanceOf(replica), CancellationToken.None);
        rewritten!.Json.Should().Be(ReleasedCheckpointWithTheNewSensorFieldsJson);
    }

    private static readonly string ReleasedCheckpointWithTheNewSensorFieldsJson = ReleasedCheckpointJson.Trim().Replace(
        "\"radon\":null,",
        "\"radon\":null,\"rainDetected\":null,\"freezeDetected\":null,\"energyPrice\":null,\"energyPriceCurrency\":null,");

    private const string ReleasedCheckpointJson =
        """
        {"schemaVersion":1,"adapters":{"AA:BB:CC:DD:EE:01":{"publicKeyHex":"1122334455667788990011223344556677889900112233445566778899001122","lastSeenUtc":"2026-11-09T11:17:24.4698038+00:00"}},"devices":{"AA:BB:CC:DD:EE:01":{"deviceKind":"sensor","temperature":{"stateKey":"temperature","displayName":"Temperature","isControllable":false,"minValue":null,"maxValue":null,"step":null,"unit":"\u00B0C"},"humidity":null,"illuminance":null,"motionDetected":null,"batteryLow":null,"batteryLevel":null,"contactOpen":null,"co2":null,"voc":null,"pm1":null,"pm25":null,"pm10":null,"formaldehyde":null,"airQualityIndex":null,"soilMoisture":null,"noise":null,"uvIndex":null,"power":null,"energy":null,"voltage":null,"current":null,"occupancyDetected":null,"presenceDetected":null,"leakDetected":null,"vibrationDetected":null,"tamperDetected":null,"gasDetected":null,"pressure":null,"linkQuality":null,"flow":null,"carbonMonoxide":null,"nitrogenDioxide":null,"ozone":null,"radon":null,"sourceId":"AA:BB:CC:DD:EE:01","friendlyName":"Sensor","sourceTopic":null,"unmappedProperties":null,"replacements":null}}}
        """;

    [Fact]
    public async Task A_Checkpoint_Carries_No_Bindkey_And_No_Pending_Marker()
    {
        var (plugin, _, _, _) = await NewPluginAsync();
        const string bindkey = "00112233445566778899aabbccddeeff";
        await plugin.PersistBindkeyAsync(Mac, bindkey, CancellationToken.None);
        await plugin.NotifyBindkeyUpdatedAsync(Mac, bindkey, CancellationToken.None);
        await plugin.ObserveAsync(StateObservation(plugin, Mac, PubKey), CancellationToken.None);

        var checkpoint = await plugin.CreateCheckpointAsync(InstanceOf(plugin), CancellationToken.None);

        checkpoint!.Json.Should().NotContain(bindkey, "a checkpoint crosses replicas and must carry no secret");
        checkpoint.Json.Should().NotContain("bindkey");
    }

    [Fact]
    public async Task A_Gap_Stops_The_Plugin_Vouching_For_What_It_Publishes()
    {
        var (plugin, _, _, _) = await NewPluginAsync();
        await plugin.ObserveAsync(StateObservation(plugin, Mac, PubKey), CancellationToken.None);
        (await plugin.CreateCheckpointAsync(InstanceOf(plugin), CancellationToken.None))!.Complete.Should().BeTrue();

        await plugin.OnObservationGapAsync(
            new AdapterObservationGap(InstanceOf(plugin), ObservationGapReason.TrimmedPast), CancellationToken.None);

        (await plugin.CreateCheckpointAsync(InstanceOf(plugin), CancellationToken.None))!.Complete.Should().BeFalse(
            "state this replica knows it is missing must not be published as whole");
    }

    [Fact]
    public async Task Every_Well_Known_Stream_Is_Either_Observed_Or_Deliberately_Withheld()
    {
        var (plugin, _, _, _) = await NewPluginAsync();
        var withheld = Array.Empty<ObservedTelemetry>();

        foreach (var flag in Enum.GetValues<ObservedTelemetry>().Where(f => f != ObservedTelemetry.None))
        {
            (plugin.ObservedTelemetry.HasFlag(flag) || withheld.Contains(flag)).Should().BeTrue(
                $"{flag} is neither replicated nor recorded as deliberately withheld");
        }

        plugin.ObservedDataKinds.Should().BeEquivalentTo([BluetoothPlugin.RadioHealthDataKind],
            "the radio state is the only private data kind the sidecar publishes");
    }

    [Fact]
    public async Task An_Observed_Degraded_Radio_Degrades_This_Replicas_Health()
    {
        var (plugin, _, _, _) = await NewPluginAsync();
        var payload = JsonSerializer.Serialize(new
        {
            instanceId = "bt-1", status = "degraded", lastError = "BLE discovery could not start", timestamp = DateTimeOffset.UtcNow,
        });

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        await plugin.ObserveAsync(Observation(plugin, BluetoothPlugin.RadioHealthDataKind, payload, null), CancellationToken.None);

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded,
            "every replica answers health requests, not only the one holding the session");
    }

    [Fact]
    public async Task A_Rotated_Key_On_A_Newer_Frame_Becomes_The_One_This_Replica_Seals_With()
    {
        var (plugin, _, commands, _) = await NewPluginAsync();
        var original = new AdapterSecretEncryptor();
        var rotated = new AdapterSecretEncryptor();
        await plugin.ObserveAsync(
            StateObservation(plugin, Mac, original.PublicKeyHex, receivedAt: DateTimeOffset.UtcNow - TimeSpan.FromSeconds(30)),
            CancellationToken.None);
        await plugin.ObserveAsync(StateObservation(plugin, Mac, rotated.PublicKeyHex), CancellationToken.None);

        await plugin.NotifyBindkeyUpdatedAsync(Mac, Bindkey, CancellationToken.None);

        var (_, ciphertext) = commands.LastConfigureCiphertext(Mac);
        rotated.Decrypt(ciphertext!).Should().Be(Bindkey, "only the newest key the adapter published can still seal");
        original.Invoking(o => o.Decrypt(ciphertext!)).Should().Throw<CryptographicException>();
    }

    [Fact]
    public async Task A_Replayed_Older_Frame_Never_Installs_The_Key_It_Was_Carrying()
    {
        var (plugin, _, commands, _) = await NewPluginAsync();
        var current = new AdapterSecretEncryptor();
        var superseded = new AdapterSecretEncryptor();
        await plugin.ObserveAsync(StateObservation(plugin, Mac, current.PublicKeyHex), CancellationToken.None);
        await plugin.ObserveAsync(
            StateObservation(plugin, Mac, superseded.PublicKeyHex, receivedAt: DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1)),
            CancellationToken.None);

        await plugin.NotifyBindkeyUpdatedAsync(Mac, Bindkey, CancellationToken.None);

        var (_, ciphertext) = commands.LastConfigureCiphertext(Mac);
        current.Decrypt(ciphertext!).Should().Be(Bindkey);
        superseded.Invoking(o => o.Decrypt(ciphertext!)).Should().Throw<CryptographicException>(
            "sealing to a superseded key reports success while the adapter cannot decrypt it");
    }

    [Fact]
    public async Task A_Device_Clock_Running_Fast_Cannot_Keep_An_Adapter_Online_After_It_Stops_Talking()
    {
        var (plugin, _, _, _) = await NewPluginAsync();
        var skewed = new DeviceStateMessage(Mac,
            new Dictionary<string, object> { [BluetoothPlugin.AdapterPublicKeyStateKey] = PubKey },
            Timestamp: DateTimeOffset.UtcNow + TimeSpan.FromDays(3));
        var landedLongAgo = DateTimeOffset.UtcNow - TimeSpan.FromHours(1);

        await plugin.ObserveAsync(
            Observation(plugin, SessionDataKinds.State, JsonSerializer.Serialize(skewed), landedLongAgo),
            CancellationToken.None);

        plugin.OnlineAdapterCount().Should().Be(0, "the owner received this an hour ago, whatever the device thinks");
    }

    [Fact]
    public async Task A_Checkpoint_This_Plugin_Refuses_Leaves_It_No_Worse_Than_It_Already_Was()
    {
        var (plugin, _, _, _) = await NewPluginAsync();
        await plugin.ObserveAsync(StateObservation(plugin, Mac, PubKey), CancellationToken.None);
        var fromTheFuture = "{\"schemaVersion\":99,\"adapters\":{},\"devices\":{}}";

        var restoring = async () =>
            await plugin.RestoreCheckpointAsync(InstanceOf(plugin), fromTheFuture, CancellationToken.None);

        await restoring.Should().ThrowAsync<JsonException>();
        (await plugin.CreateCheckpointAsync(InstanceOf(plugin), CancellationToken.None))!.Complete.Should().BeTrue(
            "a checkpoint it could not read tells it nothing about its own view");
    }

    [Fact]
    public async Task An_Unclassified_Rediscovery_Never_Demotes_A_Device_That_Was_Already_Typed()
    {
        var (plugin, _, _, _) = await NewPluginAsync();
        await plugin.ObserveAsync(DiscoveryObservation(plugin, Mac, "Sensor", "Temperature"), CancellationToken.None);
        var typed = plugin.DiscoveredDevices.Values.Single(d => d.SourceId == Mac).GetType();

        var bare = new DiscoveredDeviceMessage(Mac, "Xiaomi", FriendlyName: "Sensor");
        await plugin.ObserveAsync(
            Observation(plugin, SessionDataKinds.Discovered, JsonSerializer.Serialize(bare), null), CancellationToken.None);

        plugin.DiscoveredDevices.Values.Single(d => d.SourceId == Mac).Should().BeOfType(typed,
            "a device demoted to unknown stops emitting the typed state it emitted a moment ago");
    }

    private static WorkloadInstanceRef InstanceOf(BluetoothPlugin plugin) => new(Guid.NewGuid(), "ble-adapter");

    private static AdapterObservation StateObservation(
        BluetoothPlugin plugin, string mac, string pubKey, DateTimeOffset? receivedAt = null)
    {
        var telemetry = new Dictionary<string, object>
        {
            [BluetoothPlugin.AdapterPublicKeyStateKey] = pubKey,
            ["temperature"] = 21.5,
        };
        var message = new DeviceStateMessage(mac, telemetry, Timestamp: receivedAt);
        return Observation(plugin, SessionDataKinds.State, JsonSerializer.Serialize(message), receivedAt);
    }

    private static AdapterObservation DiscoveryObservation(
        BluetoothPlugin plugin, string mac, string friendlyName, params string[] capabilities)
    {
        var payload = JsonSerializer.SerializeToElement(
            new { capabilities, telemetryKeys = capabilities.Select(c => c.ToLowerInvariant()) });
        var message = new DiscoveredDeviceMessage(mac, "Xiaomi", FriendlyName: friendlyName, Capabilities: capabilities,
            Metadata: new Dictionary<string, object> { [BluetoothPlugin.BleDiscoveryMetadataKey] = payload });
        return Observation(plugin, SessionDataKinds.Discovered, JsonSerializer.Serialize(message), null);
    }

    private static AdapterObservation SnapshotObservation(
        BluetoothPlugin plugin, string mac, string pubKey, string friendlyName)
    {
        var telemetry = new Dictionary<string, object> { [BluetoothPlugin.AdapterPublicKeyStateKey] = pubKey };
        var payload = new SnapshotPayload(
            [new DiscoveredDeviceMessage(mac, "Xiaomi", FriendlyName: friendlyName, Capabilities: ["Temperature"])],
            [new DeviceStateMessage(mac, telemetry, Timestamp: null)]);
        return Observation(plugin, "snapshot", JsonSerializer.Serialize(payload), null);
    }

    private static AdapterObservation Observation(
        BluetoothPlugin plugin, string kind, string payloadJson, DateTimeOffset? receivedAt) =>
        new(InstanceOf(plugin), Guid.NewGuid(), 1, kind, payloadJson, Guid.NewGuid().ToString("N"),
            receivedAt ?? DateTimeOffset.UtcNow);

    private static async Task<(BluetoothPlugin Plugin, RecordingDeviceEventSink Sink,
        FakeWorkloadCommandSender Commands, FakeBluetoothObjectStorage Storage)> NewPluginAsync()
    {
        var host = new BluetoothTestHostServices();
        var sink = new RecordingDeviceEventSink();
        host.DeviceEvents = sink;
        var commands = new FakeWorkloadCommandSender();
        host.With<IWorkloadCommandSender>(commands);

        var plugin = new BluetoothPlugin(Guid.NewGuid(), host);
        await plugin.StartAsync(CancellationToken.None);
        return (plugin, sink, commands, host.ObjectStorageFake);
    }
}
