using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Ble.Decoding;
using Reeve.Adapters.Protocol.MockGateway;
using Xunit;

namespace Reeve.Adapters.Bluetooth.ConformanceTests;

public sealed class BluetoothSessionConformanceTests : IClassFixture<SessionConformanceScenario>
{
    private const string RadioHealthDataKind = "bluetooth.radio-health";

    private readonly SessionConformanceScenario _scenario;

    public BluetoothSessionConformanceTests(SessionConformanceScenario scenario) => _scenario = scenario;

    private GatewayFrameRecorder Recorder => _scenario.Recorder;

    private string Because => _scenario.Transcript();

    [Fact]
    public void EveryHelloIsWellFormedAndBindsTheAdaptersOwnIdentity()
    {
        Recorder.AcceptedHellos.Should().NotBeEmpty(
            "the gateway must have accepted at least one HELLO from the adapter.\n" + Because);

        for (var i = 0; i < Recorder.AcceptedHellos.Count; i++)
        {
            var hello = Recorder.AcceptedHellos[i];

            var verdict = HelloConformance.Verify(hello, _scenario.InstanceId);
            verdict.IsValid.Should().BeTrue(
                $"HELLO #{i} must satisfy HelloConformance; error was {verdict.Error}.\n" + Because);

            hello.SpecHash.Should().Be(SessionConformanceScenario.SpecHash,
                $"HELLO #{i} must echo REEVE_SPEC_HASH verbatim.\n" + Because);
            hello.AppVersion.Should().Be(SessionConformanceScenario.AppVersion,
                $"HELLO #{i} must echo the adapter appVersion.\n" + Because);
            hello.InstanceId.Should().Be(_scenario.InstanceId.ToString(),
                $"HELLO #{i} must claim the instance the gateway route is bound to.\n" + Because);

            hello.Protocol.Version.Should().Be(ProtocolConstants.Version,
                $"HELLO #{i} must advertise the protocol version the linked SDK implements.\n" + Because);
            hello.Protocol.MinSupported.Should().Be(ProtocolConstants.Version,
                $"HELLO #{i} must advertise the oldest protocol version it supports.\n" + Because);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void SnapshotPrecedesEveryDataFrameInEverySession(int sessionOrdinal)
    {
        Recorder.ConnectionCount.Should().BeGreaterThan(sessionOrdinal,
            $"the adapter must have established connection #{sessionOrdinal}.\n" + Because);

        var frames = Recorder.FramesForSession(sessionOrdinal);

        frames.Count(f => f.Type == SessionFrameType.Data).Should().BeGreaterThan(0,
            $"session #{sessionOrdinal} must carry incremental DATA for the ordering check to mean anything.\n" + Because);

        Recorder.SnapshotPrecededDataInSession(sessionOrdinal).Should().BeTrue(
            $"session #{sessionOrdinal} must open with a full-state SNAPSHOT before any incremental DATA.\n" + Because);

        var firstDataPlane = frames.FirstOrDefault(f =>
            f.Type is SessionFrameType.Snapshot or SessionFrameType.Data);
        firstDataPlane.Should().NotBeNull();
        firstDataPlane!.Type.Should().Be(SessionFrameType.Snapshot,
            $"the first data-plane frame of session #{sessionOrdinal} must be the SNAPSHOT.\n" + Because);
    }

    [Fact]
    public void ReconnectRepeatsTheHandshakeAndRebuildsTheSnapshotFromLiveState()
    {
        Recorder.ConnectionCount.Should().BeGreaterThanOrEqualTo(2,
            "a forced disconnect must be answered by a real reconnect on a fresh socket.\n" + Because);
        Recorder.AcceptedHellos.Should().HaveCountGreaterThanOrEqualTo(2,
            "the reconnected session must present a fresh HELLO.\n" + Because);
        Recorder.ProtocolViolations.Should().BeEmpty(
            "the adapter must never re-send HELLO in-band on a live socket.\n" + Because);

        var snapshots = Recorder.Snapshots();
        snapshots.Should().HaveCountGreaterThanOrEqualTo(2,
            "every (re)connect must push its own SNAPSHOT.\n" + Because);
        Recorder.FramesForSession(1).Should().Contain(f => f.Type == SessionFrameType.Snapshot,
            "the SNAPSHOT for the reconnect must be sent on the RECONNECTED socket, not counted from the first one.\n" + Because);

        var first = snapshots[0];
        var afterReconnect = snapshots[1];

        first.Devices.Should().NotContain(d => d.ExternalId == SessionConformanceScenario.DeviceInSessionZero,
            "that device had not been seen yet when the first snapshot was built — if it appears, the scenario is not proving freshness.\n" + Because);

        afterReconnect.Devices.Should().Contain(d => d.ExternalId == SessionConformanceScenario.DeviceInSessionZero,
            "the reconnect SNAPSHOT must be REBUILT from live state (BuildSnapshotAsync), so it must carry the device discovered during the previous session.\n" + Because);
        afterReconnect.States.Should().Contain(s => s.ExternalId == SessionConformanceScenario.DeviceInSessionZero,
            "the reconnect SNAPSHOT must resynchronise the latest telemetry too, not just the device list.\n" + Because);
    }

    [Fact]
    public void EveryCommandRoundTripsThroughTheOwnerCarryingItsOwnCorrelationId()
    {
        _scenario.IssuedCorrelationIds.Should().OnlyHaveUniqueItems(
            "the scenario must issue distinct ids, otherwise a constant-echoing handler would pass.");

        _scenario.CommandResponses.Should().HaveCountGreaterThanOrEqualTo(3,
            "each inbound COMMAND must be answered with a COMMAND_RESPONSE frame.\n" + Because);

        for (var i = 0; i < _scenario.IssuedCorrelationIds.Count; i++)
        {
            _scenario.CommandResponses[i].CorrelationId.Should().Be(_scenario.IssuedCorrelationIds[i],
                $"response #{i} must carry the correlation id of the COMMAND it answers.\n" + Because);
        }

        Response(_scenario.ConfigureCorrelationId).Success.Should().BeTrue(
            "the configure COMMAND carried a bindkey sealed to this adapter's public key.\n" + Because);

        Response(_scenario.RemoveCorrelationId).Success.Should().BeTrue(
            "the configure COMMAND with a null ciphertext removes the stored bindkey.\n" + Because);

        var unknown = Response(_scenario.UnknownKindCorrelationId);
        unknown.Success.Should().BeFalse(Because);
        unknown.ErrorCode.Should().Be("unsupported_command", Because);
    }

    [Fact]
    public void EveryDataFrameCarriesAWellKnownSessionDataKindOrTheRadioHealthKindMatchingItsPayload()
    {
        var data = Recorder.FramesOfType(SessionFrameType.Data);
        data.Should().NotBeEmpty("the adapter must have emitted incremental DATA.\n" + Because);

        foreach (var frame in data)
        {
            (SessionDataKinds.IsWellKnown(frame.Envelope.DataKind) || frame.Envelope.DataKind == RadioHealthDataKind).Should().BeTrue(
                $"DATA frame {frame.MessageId} carried dataKind '{frame.Envelope.DataKind}', which is neither a well-known SessionDataKinds constant nor '{RadioHealthDataKind}'.\n" + Because);
        }

        var radio = data.Where(f => f.Envelope.DataKind == RadioHealthDataKind).ToList();
        radio.Should().NotBeEmpty($"the radio state must reach the plugin as dataKind '{RadioHealthDataKind}'.\n" + Because);
        radio.Should().OnlyContain(f => f.Envelope.Payload!.Value.GetProperty("instanceId").GetString() == _scenario.InstanceId.ToString(),
            $"every '{RadioHealthDataKind}' frame must name the adapter instance it reports on.\n" + Because);
        radio[^1].Envelope.Payload!.Value.GetProperty("status").GetString().Should().Be("online",
            "once discovery runs the radio reports online.\n" + Because);

        var states = Payloads<DeviceStateMessage>(data, SessionDataKinds.State);
        states.Should().NotBeEmpty($"a BLE advertisement must be published as dataKind '{SessionDataKinds.State}'.\n" + Because);
        states.Should().OnlyContain(s => s.Telemetry != null && s.Telemetry.Count > 0,
            $"every '{SessionDataKinds.State}' frame must bind to a DeviceStateMessage with telemetry.\n" + Because);
        states.Should().Contain(
            s => s.ExternalId == SessionConformanceScenario.DeviceInSessionZero && s.Telemetry.ContainsKey("temperature"),
            $"the decoded MiBeacon temperature must be published as '{SessionDataKinds.State}' telemetry.\n" + Because);

        var discovered = Payloads<DiscoveredDeviceMessage>(data, SessionDataKinds.Discovered);
        discovered.Should().NotBeEmpty($"a newly-seen BLE device must be published as dataKind '{SessionDataKinds.Discovered}'.\n" + Because);
        discovered.Should().OnlyContain(d => !string.IsNullOrWhiteSpace(d.Vendor),
            $"every '{SessionDataKinds.Discovered}' frame must bind to a DiscoveredDeviceMessage.\n" + Because);

        var health = Payloads<AdapterHealthMessage>(data, SessionDataKinds.Health);
        health.Should().NotBeEmpty($"the periodic adapter health frame must be published as dataKind '{SessionDataKinds.Health}'.\n" + Because);
        health.Should().OnlyContain(h => h.AdapterType == "bluetooth",
            $"every '{SessionDataKinds.Health}' frame must bind to this adapter's AdapterHealthMessage.\n" + Because);
        health[^1].Status.Should().Be(AdapterStatus.Online,
            $"once discovery runs the adapter reports Online; only the frames before the first start may be Degraded.\n" + Because);
    }

    [Fact]
    public void EveryStateFrameCarriesTheAdapterPublicKeyAndEveryDiscoveryFrameTheBleVendorPayload()
    {
        var data = Recorder.FramesOfType(SessionFrameType.Data);

        var incrementalStates = Payloads<DeviceStateMessage>(data, SessionDataKinds.State);
        var snapshotStates = Recorder.Snapshots().SelectMany(s => s.States).ToList();

        incrementalStates.Should().NotBeEmpty(Because);
        snapshotStates.Should().NotBeEmpty(
            "the reconnect snapshot must resynchronise device state for this check to cover it.\n" + Because);

        foreach (var state in incrementalStates.Concat(snapshotStates))
        {
            TelemetryString(state.Telemetry, BluetoothWorker.AdapterPublicKeyTelemetryKey)
                .Should().Be(_scenario.AdapterPublicKeyHex,
                    $"device-state frame for {state.ExternalId} must carry this adapter's CURRENT public key under " +
                    $"'{BluetoothWorker.AdapterPublicKeyTelemetryKey}' — it is the plugin's only path to it.\n" + Because);
        }

        var discovered = Payloads<DiscoveredDeviceMessage>(data, SessionDataKinds.Discovered);
        discovered.Should().NotBeEmpty(Because);

        foreach (var device in discovered)
        {
            device.Metadata.Should().NotBeNull(
                $"discovery frame for {device.ExternalId} must carry Metadata.\n" + Because);
            device.Metadata!.Should().ContainKey(BluetoothWorker.BleDiscoveryMetadataKey, Because);

            var payload = device.Metadata[BluetoothWorker.BleDiscoveryMetadataKey];
            payload.Should().BeOfType<JsonElement>(Because);
            var element = (JsonElement)payload;
            element.ValueKind.Should().Be(JsonValueKind.Object,
                $"'{BluetoothWorker.BleDiscoveryMetadataKey}' must be the BLE vendor discovery OBJECT.\n" + Because);

            foreach (var field in new[] { "vendor", "capabilities", "telemetryKeys", "rssi" })
            {
                element.TryGetProperty(field, out _).Should().BeTrue(
                    $"the BLE vendor discovery payload for {device.ExternalId} must carry '{field}'.\n" + Because);
            }
        }
    }

    private AdapterCommandResponse Response(Guid correlationId) =>
        _scenario.CommandResponses.Should().ContainSingle(r => r.CorrelationId == correlationId, Because).Subject;

    private static IReadOnlyList<T> Payloads<T>(IEnumerable<RecordedFrame> frames, string dataKind) =>
        frames.Where(f => f.Envelope.DataKind == dataKind)
              .Select(f => SessionProtocol.TryReadPayload<T>(f.Envelope).Payload)
              .Where(p => p is not null)
              .Select(p => p!)
              .ToList();

    private static string? TelemetryString(IDictionary<string, object>? telemetry, string key) =>
        telemetry is not null && telemetry.TryGetValue(key, out var value) && value is JsonElement { ValueKind: JsonValueKind.String } element
            ? element.GetString()
            : null;
}

public sealed class SessionConformanceScenario : IAsyncLifetime
{
    internal const string SpecHash = "sha256:bluetooth-conformance-spec-hash";
    internal const string AppVersion = "0.0.0-conformance";

    internal const string DeviceInSessionZero = "AA:BB:CC:DD:EE:01";
    internal const string DeviceInSessionOne = "AA:BB:CC:DD:EE:02";

    private static readonly TimeSpan HealthPublishInterval = TimeSpan.FromMilliseconds(150);

    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(20);

    private readonly FakeBluetoothAdapterClient _radio = new();
    private readonly DirectoryInfo _storage = Directory.CreateTempSubdirectory("reeve-bt-");
    private readonly AdapterSecretEncryptor _encryptor = new();
    private readonly MockWorkloadGateway _gateway = new();

    private BluetoothWorker _worker = null!;

    public Guid InstanceId { get; } = Guid.NewGuid();

    public GatewayFrameRecorder Recorder => _gateway.Recorder;

    public string AdapterPublicKeyHex => _encryptor.PublicKeyHex;

    public IReadOnlyList<AdapterCommandResponse> CommandResponses { get; private set; } = [];

    public Guid ConfigureCorrelationId { get; } = Guid.NewGuid();
    public Guid RemoveCorrelationId { get; } = Guid.NewGuid();
    public Guid UnknownKindCorrelationId { get; } = Guid.NewGuid();

    public IReadOnlyList<Guid> IssuedCorrelationIds => new[]
    {
        ConfigureCorrelationId, RemoveCorrelationId, UnknownKindCorrelationId
    };

    public async ValueTask InitializeAsync()
    {
        var options = Options.Create(new BluetoothAdapterOptions
        {
            GatewayUrl = $"ws://mock-gateway.invalid/ws/workloads/{InstanceId}",
            WorkloadToken = "rwt_conformance",
            InstanceId = InstanceId.ToString(),
            SpecHash = SpecHash,
            AppVersion = AppVersion,
            HealthPublishInterval = HealthPublishInterval,
            OfflineTimeoutMinutes = 60,
            BleDiscoveryEnabled = false,
            BindkeyStorePath = Path.Combine(_storage.FullName, "bindkeys.dat")
        });

        var metrics = CreateBluetoothMetrics();

        _worker = new BluetoothWorker(
            NullLogger<BluetoothWorker>.Instance,
            options,
            _radio,
            new BleAdvertisementParser(
                [new MiBeaconDecoder(new InMemoryBindkeyStore(), NullLogger<MiBeaconDecoder>.Instance, metrics)],
                metrics),
            new InMemoryBindkeyStore(),
            new FileDeviceStore(options, NullLogger<FileDeviceStore>.Instance),
            _encryptor,
            transportFactory: _gateway,
            bleDiscoveryHook: null);

        await _worker.StartAsync(CancellationToken.None);

        await WaitAsync(() => Recorder.ConnectionCount >= 1 && Recorder.Snapshots().Count >= 1);

        _radio.Raise(MiBeaconAdvertisement(DeviceInSessionZero, TemperatureFrame));
        await WaitAsync(() =>
            HasData(0, SessionDataKinds.Discovered) && HasData(0, SessionDataKinds.State));

        await WaitAsync(() => HasData(0, SessionDataKinds.Health));

        var bindkeyHex = "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f";
        await SendAndAwaitAsync(new AdapterCommand("configure", ConfigureCorrelationId, JsonSerializer.Serialize(new
        {
            externalId = DeviceInSessionZero,
            bindkeyCiphertext = _encryptor.Encrypt(bindkeyHex, _encryptor.PublicKeyHex)
        })), expectedCount: 1);

        await SendAndAwaitAsync(new AdapterCommand("configure", RemoveCorrelationId, JsonSerializer.Serialize(new
        {
            externalId = DeviceInSessionOne,
            bindkeyCiphertext = (string?)null
        })), expectedCount: 2);

        await SendAndAwaitAsync(
            new AdapterCommand("bluetooth.not_a_real_command_kind", UnknownKindCorrelationId), expectedCount: 3);

        CommandResponses = Recorder.CommandResponses();

        var connectionsBefore = Recorder.ConnectionCount;
        await _gateway.ForceDisconnectAsync();
        await WaitAsync(() => Recorder.ConnectionCount > connectionsBefore && Recorder.Snapshots().Count >= 2);

        _radio.Raise(MiBeaconAdvertisement(DeviceInSessionOne, HumidityFrame));
        await WaitAsync(() =>
            HasData(1, SessionDataKinds.Discovered) && HasData(1, SessionDataKinds.State));
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _worker.StopAsync(stop.Token);
        }
        catch
        {
        }

        _worker.Dispose();
        _storage.Delete(recursive: true);
        await _gateway.DisposeAsync();
    }

    public string Transcript()
    {
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("── recorded gateway transcript ─────────────────────────────────────────────");
        sb.AppendLine($"connections={Recorder.ConnectionCount} hellos={Recorder.AcceptedHellos.Count} " +
                      $"violations={Recorder.ProtocolViolations.Count} frames={Recorder.Frames.Count}");
        foreach (var frame in Recorder.Frames)
        {
            var kind = frame.Envelope.DataKind is { } dk ? $" dataKind={dk}" : string.Empty;
            sb.AppendLine($"  session#{frame.SessionOrdinal} {frame.Type}{kind}");
        }

        foreach (var snapshot in Recorder.Snapshots().Select((s, i) => (s, i)))
        {
            sb.AppendLine($"  snapshot[{snapshot.i}] devices=[{string.Join(",", snapshot.s.Devices.Select(d => d.ExternalId))}] " +
                          $"states=[{string.Join(",", snapshot.s.States.Select(x => x.ExternalId))}]");
        }

        foreach (var response in Recorder.CommandResponses())
        {
            sb.AppendLine($"  commandResponse correlationId={response.CorrelationId} success={response.Success} error={response.ErrorCode ?? "-"}");
        }

        sb.AppendLine("────────────────────────────────────────────────────────────────────────────");
        return sb.ToString();
    }

    private async Task SendAndAwaitAsync(AdapterCommand command, int expectedCount)
    {
        await _gateway.SendCommandAsync(command);
        await WaitAsync(() => Recorder.CommandResponses().Count >= expectedCount);
    }

    private bool HasData(int sessionOrdinal, string dataKind) =>
        Recorder.FramesForSession(sessionOrdinal)
                .Any(f => f.Type == SessionFrameType.Data && f.Envelope.DataKind == dataKind);

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow + StepTimeout;
        while (!condition() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
    }

    private static readonly byte[] TemperatureFrame = [0x40, 0x20, 0x5B, 0x05, 0x01, 0x04, 0x10, 0x02, 0xFA, 0x00];
    private static readonly byte[] HumidityFrame = [0x40, 0x20, 0x5B, 0x05, 0x02, 0x06, 0x10, 0x02, 0xD3, 0x01];

    private static BluetoothAdvertisement MiBeaconAdvertisement(string address, byte[] serviceData) => new(
        Address: address,
        Name: null,
        Rssi: -55,
        ManufacturerData: new Dictionary<ushort, byte[]>(),
        ServiceData: new Dictionary<string, byte[]> { ["0000fe95-0000-1000-8000-00805f9b34fb"] = serviceData },
        Timestamp: DateTimeOffset.UtcNow);

    private static BluetoothMetrics CreateBluetoothMetrics()
    {
        var meterFactory = Substitute.For<IMeterFactory>();
        var meter = new Meter("Reeve.Adapters.Bluetooth.Conformance");
        meterFactory.Create(Arg.Any<MeterOptions>()).Returns(meter);
        return new BluetoothMetrics(meterFactory);
    }

    private sealed class FakeBluetoothAdapterClient : IBluetoothAdapterClient
    {
        public event EventHandler<BleSighting>? AdvertisementReceived;
        public event EventHandler<string>? ScanLost { add { } remove { } }

        public void Raise(BluetoothAdvertisement advertisement) => AdvertisementReceived?.Invoke(this, new BleSighting(advertisement, StableAddress: true));

        public Task StartDiscoveryAsync(CancellationToken ct) => Task.CompletedTask;

        public Task StopDiscoveryAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
