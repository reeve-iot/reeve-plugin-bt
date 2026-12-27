using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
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
    private readonly TemporaryDeviceStore _devices = new();
    private readonly ManualTimeProvider _time = new();

    private BluetoothWorker CreateWorker(MockWorkloadGateway gateway, IBleDecoder[]? decoders = null, BleDiscoveryHook? hook = null,
        ILogger<BluetoothWorker>? logger = null)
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
            logger ?? NullLogger<BluetoothWorker>.Instance,
            options,
            _adapterClient,
            new BleAdvertisementParser(decoders ?? Array.Empty<IBleDecoder>(), CreateBluetoothMetrics()),
            _bindkeys,
            _devices.Open(),
            _encryptor,
            transportFactory: gateway,
            bleDiscoveryHook: hook,
            timeProvider: _time);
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
    public async Task Adapter_ReportsABeaconAbsent_ThatWasLastHeardBeforeTheAdapterRestarted()
    {
        await using (var before = new MockWorkloadGateway())
        {
            await StartAsync(CreateWorker(before, [new IbeaconDecoder()]), before);
            _adapterClient.RaiseAdvertisement(Beacon(Tag));
            await AsyncWait.UntilAsync(() => States(before, Tag).Count > 0, "the tag is reported present");
            await StopWorkerAsync();
        }

        await using var after = new MockWorkloadGateway();
        await StartAsync(CreateWorker(after, [new IbeaconDecoder()]), after);
        await AsyncWait.UntilAsync(() => after.Recorder.Snapshots().Any(s => s.Devices.Any(d => d.ExternalId == Tag)),
            "the restarted adapter still knows the tag");
        _time.Advance(TimeSpan.FromMinutes(61));

        await AsyncWait.UntilAsync(() => States(after, Tag).Any(s => s.Telemetry["presence"].ToString() == "False"),
            "the tag that never came back is reported absent");
    }

    [Fact]
    public async Task Adapter_ThatCannotSaveItsDevices_LogsOneErrorPerFailurePeriod_AndSavesThemOnceItCan()
    {
        var log = new ListLogger<BluetoothWorker>();
        int Errors() => log.Levels.Count(l => l == LogLevel.Error);
        var staged = _devices.FilePath + ".tmp";
        async Task SweepWithAFailedSaveAsync()
        {
            File.Delete(staged);
            _time.Advance(TimeSpan.FromSeconds(15));
            await AsyncWait.UntilAsync(() => File.Exists(staged), "the adapter tries to save again");
        }

        await using var gateway = new MockWorkloadGateway();
        await StartAsync(CreateWorker(gateway, [new IbeaconDecoder()], logger: log), gateway);
        Directory.CreateDirectory(_devices.FilePath);
        _adapterClient.RaiseAdvertisement(Beacon(Tag));
        await AsyncWait.UntilAsync(() => States(gateway, Tag).Count > 0, "the tag is announced");

        await SweepWithAFailedSaveAsync();
        await AsyncWait.UntilAsync(() => Errors() == 1, "the failure is logged");
        await SweepWithAFailedSaveAsync();
        await SweepWithAFailedSaveAsync();
        Errors().Should().Be(1);

        Directory.Delete(_devices.FilePath);
        _time.Advance(TimeSpan.FromSeconds(15));
        await AsyncWait.UntilAsync(() => File.Exists(_devices.FilePath), "the devices are saved once the volume is writable");
        _devices.Open().Load().Devices.Should().ContainSingle().Which.ExternalId.Should().Be(Tag);

        File.Delete(_devices.FilePath);
        Directory.CreateDirectory(_devices.FilePath);
        _adapterClient.RaiseAdvertisement(Beacon("C0:11:22:33:44:56"));
        await AsyncWait.UntilAsync(() => States(gateway, "C0:11:22:33:44:56").Count > 0, "another tag is announced");
        await SweepWithAFailedSaveAsync();
        await AsyncWait.UntilAsync(() => Errors() == 2, "a new failure is logged again");
    }

    [Fact]
    public async Task Adapter_ReportsABeaconOnlyFromAStableAddress()
    {
        await using var gateway = new MockWorkloadGateway();
        await StartAsync(CreateWorker(gateway, [new IbeaconDecoder()]), gateway);

        _adapterClient.RaiseAdvertisement(Beacon("5A:00:00:00:00:01"), stableAddress: false);
        _adapterClient.RaiseAdvertisement(Beacon(Tag));

        await AsyncWait.UntilAsync(() => States(gateway, Tag).Count > 0, "the tag heard after the rotating one is reported");
        States(gateway, "5A:00:00:00:00:01").Should().BeEmpty();
        Discoveries(gateway, "5A:00:00:00:00:01").Should().BeEmpty();
    }

    [Fact]
    public async Task Adapter_KeepsTheNameOfASensor_ThatAlsoSendsIBeacon()
    {
        await using var gateway = new MockWorkloadGateway();
        await StartAsync(CreateWorker(gateway,
            [new MiBeaconDecoder(new InMemoryBindkeyStore(), NullLogger<MiBeaconDecoder>.Instance), new IbeaconDecoder()]), gateway);

        _adapterClient.RaiseAdvertisement(AdvFe95(Tag, [0x40, 0x20, 0x5B, 0x05, 0x01, 0x04, 0x10, 0x02, 0xFA, 0x00]));
        _adapterClient.RaiseAdvertisement(Beacon(Tag));

        await AsyncWait.UntilAsync(() => Discoveries(gateway, Tag).Count == 2, "the beacon's capability is announced");
        var announced = Discoveries(gateway, Tag);
        announced[1].Capabilities.Should().BeEquivalentTo("Temperature", IbeaconDecoder.Capability);
        announced[1].Vendor.Should().Be("Xiaomi").And.Be(announced[0].Vendor);
        announced[1].FriendlyName.Should().Be(announced[0].FriendlyName);
        announced[1].ProductId.Should().Be(announced[0].ProductId);
    }

    private const string Tag = "C0:11:22:33:44:55";

    private static async Task StartAsync(BluetoothWorker worker, MockWorkloadGateway gateway)
    {
        await worker.StartAsync(CancellationToken.None);
        await AsyncWait.UntilAsync(() => gateway.Recorder.Snapshots().Count > 0, "session established");
    }

    private static List<DeviceStateMessage> States(MockWorkloadGateway gateway, string address) =>
        gateway.Recorder.FramesOfType(SessionFrameType.Data)
            .Select(f => SessionProtocol.TryReadPayload<DeviceStateMessage>(f.Envelope).Payload)
            .OfType<DeviceStateMessage>()
            .Where(s => s.Telemetry is not null && s.ExternalId == address)
            .ToList();

    private static List<DiscoveredDeviceMessage> Discoveries(MockWorkloadGateway gateway, string address) =>
        gateway.Recorder.FramesOfType(SessionFrameType.Data)
            .Select(f => SessionProtocol.TryReadPayload<DiscoveredDeviceMessage>(f.Envelope).Payload)
            .OfType<DiscoveredDeviceMessage>()
            .Where(d => d.Vendor is not null && d.ExternalId == address)
            .ToList();

    private static BluetoothAdvertisement Beacon(string address) => new(address, null, -59,
        new Dictionary<ushort, byte[]> { [0x004C] = Convert.FromHexString("0215E2C56DB5DFFB48D2B060D0F5A71096E000010002C5") },
        new Dictionary<string, byte[]>(), DateTimeOffset.UnixEpoch);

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
        await StopWorkerAsync();
        _devices.Dispose();
    }

    private async Task StopWorkerAsync()
    {
        if (_worker is not null)
        {
            try { await _worker.StopAsync(CancellationToken.None); }
            catch { }
            _worker.Dispose();
            _worker = null;
        }
    }

    private sealed class FakeBluetoothAdapterClient : IBluetoothAdapterClient
    {
        public event EventHandler<BleSighting>? AdvertisementReceived;
        public event EventHandler<string>? ScanLost { add { } remove { } }
        public void RaiseAdvertisement(BluetoothAdvertisement adv, bool stableAddress = true) =>
            AdvertisementReceived?.Invoke(this, new BleSighting(adv, stableAddress));
        public Task StartDiscoveryAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopDiscoveryAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
