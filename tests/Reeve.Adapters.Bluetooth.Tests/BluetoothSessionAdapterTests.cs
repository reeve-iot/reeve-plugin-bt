using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Bluetooth.Discovery;
using Reeve.Adapters.Protocol.MockGateway;
using Xunit;
using Reeve.Ble.Decoding;

namespace Reeve.Adapters.Bluetooth.Tests;

public sealed class BluetoothSessionAdapterTests : IAsyncDisposable
{
    private readonly Guid _instance = Guid.NewGuid();
    private BluetoothWorker? _worker;
    private readonly FakeBluetoothAdapterClient _adapterClient = new();
    private readonly AdapterSecretEncryptor _encryptor = new();
    private readonly InMemoryBindkeyStore _bindkeys = new();

    private BluetoothWorker CreateWorker(MockWorkloadGateway gateway, IBleDecoder[]? decoders = null, BleDiscoveryHook? hook = null)
    {
        var options = Options.Create(new BluetoothAdapterOptions
        {
            GatewayUrl = $"ws://in-memory/ws/workloads/{_instance}",
            WorkloadToken = "rwt_bt",
            InstanceId = _instance.ToString(),
            SpecHash = "sha256:bt",
            AppVersion = "1.0.0",
            BleDiscoveryEnabled = true,
            OfflineTimeoutMinutes = 60,
            HealthPublishInterval = TimeSpan.FromMilliseconds(50)
        });

        _worker = new BluetoothWorker(
            NullLogger<BluetoothWorker>.Instance,
            options,
            _adapterClient,
            new BleAdvertisementParser(decoders ?? Array.Empty<IBleDecoder>(), CreateBluetoothMetrics()),
            _bindkeys,
            _encryptor,
            transportFactory: gateway,
            bleDiscoveryHook: hook);
        return _worker;
    }

    private static BluetoothMetrics CreateBluetoothMetrics()
    {
        var meterFactory = Substitute.For<IMeterFactory>();
        var meter = new Meter("Reeve.Adapters.Bluetooth.Tests");
        meterFactory.Create(Arg.Any<MeterOptions>()).Returns(meter);
        return new BluetoothMetrics(meterFactory);
    }

    [Fact]
    public async Task Adapter_MergesRotatingTelemetry_AcrossFrames()
    {
        await using var gateway = new MockWorkloadGateway();
        var decoder = new MiBeaconDecoder(new InMemoryBindkeyStore(), NullLogger<MiBeaconDecoder>.Instance, CreateBluetoothMetrics());
        var worker = CreateWorker(gateway, new IBleDecoder[] { decoder });

        await worker.StartAsync(CancellationToken.None);
        await AsyncWait.UntilAsync(() => gateway.CurrentSession?.IsEstablished == true, "session established");

        _adapterClient.RaiseAdvertisement(AdvFe95("AA:BB:CC:DD:EE:20",
            new byte[] { 0x40, 0x20, 0x5B, 0x05, 0x01, 0x04, 0x10, 0x02, 0xFA, 0x00 }));
        _adapterClient.RaiseAdvertisement(AdvFe95("AA:BB:CC:DD:EE:20",
            new byte[] { 0x40, 0x20, 0x5B, 0x05, 0x02, 0x06, 0x10, 0x02, 0xD3, 0x01 }));

        await AsyncWait.UntilAsync(
            () => gateway.Recorder.FramesOfType(SessionFrameType.Data)
                         .Select(f => SessionProtocol.TryReadPayload<DeviceStateMessage>(f.Envelope).Payload)
                         .Any(s => s is { Telemetry: not null }
                                   && s.ExternalId == "AA:BB:CC:DD:EE:20"
                                   && s.Telemetry.ContainsKey("temperature")
                                   && s.Telemetry.ContainsKey("humidity")),
            "the accumulated device state must carry temperature AND humidity together across rotating frames");
    }

    [Fact]
    public async Task Adapter_PublishesNothingForRotatingPhoneAddresses_AndKeepsThemOutOfTheSnapshot()
    {
        await using var gateway = new MockWorkloadGateway();
        var decoder = new MiBeaconDecoder(new InMemoryBindkeyStore(), NullLogger<MiBeaconDecoder>.Instance, CreateBluetoothMetrics());
        var worker = CreateWorker(gateway, new IBleDecoder[] { decoder });

        await worker.StartAsync(CancellationToken.None);
        await AsyncWait.UntilAsync(() => gateway.CurrentSession?.IsEstablished == true, "session established");

        for (var i = 0; i < 300; i++)
        {
            _adapterClient.RaiseAdvertisement(new BluetoothAdvertisement($"5A:00:00:00:{i >> 8:X2}:{i & 0xFF:X2}", null, -60,
                new Dictionary<ushort, byte[]> { [0x004C] = [0x10, 0x05, 0x01] }, new Dictionary<string, byte[]>(), DateTimeOffset.UtcNow));
        }
        _adapterClient.RaiseAdvertisement(AdvFe95("AA:BB:CC:DD:EE:20",
            new byte[] { 0x40, 0x20, 0x5B, 0x05, 0x01, 0x04, 0x10, 0x02, 0xFA, 0x00 }));

        await AsyncWait.UntilAsync(
            () => gateway.Recorder.FramesOfType(SessionFrameType.Data)
                         .Select(f => SessionProtocol.TryReadPayload<DeviceStateMessage>(f.Envelope).Payload)
                         .Any(s => s?.ExternalId == "AA:BB:CC:DD:EE:20"),
            "the sensor's state reaches the gateway");

        var dataFrames = gateway.Recorder.FramesOfType(SessionFrameType.Data).ToList();
        dataFrames.Select(f => SessionProtocol.TryReadPayload<DeviceStateMessage>(f.Envelope).Payload?.ExternalId)
            .Concat(dataFrames.Select(f => SessionProtocol.TryReadPayload<DiscoveredDeviceMessage>(f.Envelope).Payload?.ExternalId))
            .Should().NotContain(id => id != null && id.StartsWith("5A:"));

        var snapshot = await worker.BuildSnapshotAsync(CancellationToken.None);
        snapshot.Devices.Select(d => d.ExternalId).Should().Equal("AA:BB:CC:DD:EE:20");
        snapshot.States.Select(s => s.ExternalId).Should().Equal("AA:BB:CC:DD:EE:20");
    }

    [Fact]
    public async Task Adapter_PublishesASwitchBotContactSensor_WithItsBinaryReadings()
    {
        await using var gateway = new MockWorkloadGateway();
        var worker = CreateWorker(gateway, new IBleDecoder[] { new SwitchBotDecoder() });

        await worker.StartAsync(CancellationToken.None);
        await AsyncWait.UntilAsync(() => gateway.CurrentSession?.IsEstablished == true, "session established");

        _adapterClient.RaiseAdvertisement(new BluetoothAdvertisement("CB:39:CD:C4:3D:46", null, -58,
            new Dictionary<ushort, byte[]> { [0x0969] = Convert.FromHexString("CB39CDC43D46849C0017005144") },
            new Dictionary<string, byte[]> { ["0000fd3d-0000-1000-8000-00805f9b34fb"] = Convert.FromHexString("6440DA020017005144") },
            DateTimeOffset.UtcNow));

        DeviceStateMessage? state = null;
        await AsyncWait.UntilAsync(
            () => (state = gateway.Recorder.FramesOfType(SessionFrameType.Data)
                      .Select(f => SessionProtocol.TryReadPayload<DeviceStateMessage>(f.Envelope).Payload)
                      .FirstOrDefault(s => s is { Telemetry: not null } && s.ExternalId == "CB:39:CD:C4:3D:46")) is not null,
            "the contact sensor's state reaches the gateway");

        state!.Telemetry["contact"].ToString().Should().Be("True");
        state.Telemetry["motion"].ToString().Should().Be("True");
        state.Telemetry["battery"].ToString().Should().Be("90");
        var discovery = gateway.Recorder.FramesOfType(SessionFrameType.Data)
            .Select(f => SessionProtocol.TryReadPayload<DiscoveredDeviceMessage>(f.Envelope).Payload)
            .First(d => d?.ExternalId == "CB:39:CD:C4:3D:46" && d.Vendor == "SwitchBot");
        discovery!.Capabilities.Should().BeEquivalentTo(["Motion", "Contact", "Battery"]);
        discovery.FriendlyName.Should().Be("SwitchBot Contact Sensor");
    }

    [Fact]
    public async Task A_candidate_first_heard_before_the_handshake_is_announced_once_the_session_is_up()
    {
        var helloAck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var gateway = new MockWorkloadGateway(new MockGatewayOptions { HoldHelloAck = ct => helloAck.Task.WaitAsync(ct) });
        await using var hook = new BleDiscoveryHook(_adapterClient, NullLogger<BleDiscoveryHook>.Instance);
        var worker = CreateWorker(gateway, hook: hook);
        var candidate = new BluetoothAdvertisement("C0:FF:EE:00:00:01", "Printer", -60,
            new Dictionary<ushort, byte[]>(), new Dictionary<string, byte[]>(), DateTimeOffset.UtcNow);
        var candidateId = BleDiscoveryHook.ComputeIdentifierHash(candidate.Address);

        await worker.StartAsync(CancellationToken.None);
        await AsyncWait.UntilAsync(() => gateway.Recorder.AcceptedHellos.Count == 1, "the gateway holds the HELLO_ACK");
        _adapterClient.RaiseAdvertisement(candidate);
        await hook.FlushPendingAsync();
        helloAck.SetResult();
        await AsyncWait.UntilAsync(() => gateway.Recorder.Snapshots().Count == 1, "the session sends its snapshot");

        _adapterClient.RaiseAdvertisement(candidate);

        await AsyncWait.UntilAsync(
            () => gateway.Recorder.FramesOfType(SessionFrameType.Data)
                         .Select(f => SessionProtocol.TryReadPayload<DiscoveredDeviceMessage>(f.Envelope).Payload)
                         .Any(d => d?.ExternalId == candidateId),
            "a candidate published before the session was up never reached the gateway, so it must be announced again");
    }

    [Fact]
    public async Task Configure_WithANullCiphertext_RemovesTheStoredBindkey()
    {
        await using var gateway = new MockWorkloadGateway();
        var worker = CreateWorker(gateway);
        var set = await worker.HandleCommandAsync(Configure("AA:BB:CC:DD:EE:30",
            $"\"{_encryptor.Encrypt("00112233445566778899aabbccddeeff", _encryptor.PublicKeyHex)}\""), CancellationToken.None);
        set.Success.Should().BeTrue();
        _bindkeys.GetBindkey("AA:BB:CC:DD:EE:30").Should().NotBeNull();

        var removed = await worker.HandleCommandAsync(Configure("AA:BB:CC:DD:EE:30", "null"), CancellationToken.None);

        removed.Success.Should().BeTrue(removed.ErrorMessage);
        _bindkeys.GetBindkey("AA:BB:CC:DD:EE:30").Should().BeNull("a removal must stop the adapter decoding the device");
    }

    [Theory]
    [InlineData("gatt-write")]
    [InlineData("pair")]
    public async Task CommandsOtherThanConfigure_AreRefusedAsUnsupported(string kind)
    {
        await using var gateway = new MockWorkloadGateway();
        var worker = CreateWorker(gateway);

        var response = await worker.HandleCommandAsync(
            new AdapterCommand(kind, Guid.NewGuid(), PayloadJson: "{\"address\":\"AA:BB:CC:DD:EE:31\"}"), CancellationToken.None);

        response.Success.Should().BeFalse();
        response.ErrorCode.Should().Be("unsupported_command");
    }

    private static AdapterCommand Configure(string externalId, string ciphertextJson) =>
        new("configure", Guid.NewGuid(), PayloadJson: $"{{\"externalId\":\"{externalId}\",\"bindkeyCiphertext\":{ciphertextJson}}}");

    private static BluetoothAdvertisement AdvFe95(string mac, byte[] fe95) => new(
        Address: mac,
        Name: null,
        Rssi: -55,
        ManufacturerData: new Dictionary<ushort, byte[]>(),
        ServiceData: new Dictionary<string, byte[]> { { "0000fe95-0000-1000-8000-00805f9b34fb", fe95 } },
        Timestamp: DateTimeOffset.UtcNow);

    public async ValueTask DisposeAsync()
    {
        if (_worker is not null)
        {
            try { await _worker.StopAsync(CancellationToken.None); }
            catch { }
            _worker.Dispose();
        }
    }

    private sealed class FakeBluetoothAdapterClient : IBluetoothAdapterClient
    {
        public event EventHandler<BleSighting>? AdvertisementReceived;
        public event EventHandler<string>? ScanLost { add { } remove { } }
        public void RaiseAdvertisement(BluetoothAdvertisement adv) => AdvertisementReceived?.Invoke(this, new BleSighting(adv, StableAddress: true));
        public Task StartDiscoveryAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopDiscoveryAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
