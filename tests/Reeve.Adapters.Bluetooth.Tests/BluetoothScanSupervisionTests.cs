using System.Diagnostics.Metrics;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.MockGateway;
using Reeve.Adapters.Protocol.Session;
using Reeve.Ble.Decoding;
using Xunit;

namespace Reeve.Adapters.Bluetooth.Tests;

public sealed class BluetoothScanSupervisionTests : IAsyncDisposable
{
    private readonly Guid _instance = Guid.NewGuid();
    private readonly FakeTimeProvider _time = new();
    private readonly TemporaryDeviceStore _devices = new();
    private readonly ScriptedAdapterClient _adapterClient = new();
    private BluetoothWorker? _worker;

    [Fact]
    public async Task A_failed_discovery_start_reports_degraded_and_is_retried_until_it_succeeds()
    {
        await using var gateway = new MockWorkloadGateway();
        _adapterClient.FailNextStarts(1, "No Bluetooth adapter found");
        await StartWorkerAsync(gateway);

        await AsyncWait.UntilAsync(
            () => Health(gateway).Any(h => h.Status == AdapterStatus.Degraded && h.LastErrorMessage!.Contains("No Bluetooth adapter found")),
            "a discovery start that failed must surface as Degraded health with the reason");

        await AdvanceUntilAsync(() => _adapterClient.StartCalls >= 2, "the failed start must be retried after a back-off");

        await AsyncWait.UntilAsync(
            () => Health(gateway).SkipWhile(h => h.Status != AdapterStatus.Degraded).Any(h => h.Status == AdapterStatus.Online),
            "health must return to Online once discovery runs");
    }

    [Fact]
    public async Task A_lost_scan_reports_degraded_and_discovery_is_rearmed()
    {
        await using var gateway = new MockWorkloadGateway();
        await StartWorkerAsync(gateway);

        await AsyncWait.UntilAsync(() => _adapterClient.StartCalls == 1, "discovery starts once the worker runs");
        await AsyncWait.UntilAsync(() => Health(gateway).Any(h => h.Status == AdapterStatus.Online), "a scanning adapter reports Online");

        _adapterClient.LoseScan("the Bluetooth adapter disappeared from BlueZ");

        await AsyncWait.UntilAsync(
            () => Health(gateway).Any(h => h.Status == AdapterStatus.Degraded && h.LastErrorMessage == "the Bluetooth adapter disappeared from BlueZ"),
            "a lost scan must surface as Degraded health with the reason");

        await AdvanceUntilAsync(() => _adapterClient.StartCalls >= 2, "a lost scan must be re-armed");

        await AsyncWait.UntilAsync(
            () => Health(gateway).SkipWhile(h => h.Status != AdapterStatus.Degraded).Any(h => h.Status == AdapterStatus.Online),
            "health must return to Online once discovery is re-armed");
    }

    [Fact]
    public async Task The_radio_state_reaches_the_plugin_after_the_snapshot_and_on_every_change()
    {
        await using var gateway = new MockWorkloadGateway();
        await StartWorkerAsync(gateway, TimeSpan.FromHours(1));

        await AsyncWait.UntilAsync(() => Radio(gateway).Any(r => r.Status == BluetoothRadioHealth.Online),
            "a scanning adapter reports its radio online on the session");

        _adapterClient.LoseScan("the Bluetooth adapter disappeared from BlueZ");

        await AsyncWait.UntilAsync(
            () => Radio(gateway).Any(r => r.Status == BluetoothRadioHealth.Degraded && r.LastError == "the Bluetooth adapter disappeared from BlueZ"),
            "a lost scan sends no state frames, so it must reach the plugin as its own frame");
        Radio(gateway).Should().NotBeEmpty().And.OnlyContain(r => r.InstanceId == _instance.ToString());

        var data = gateway.Recorder.Frames.ToList();
        data.FindIndex(f => f.Type == SessionFrameType.Snapshot).Should().BeLessThan(
            data.FindIndex(f => f.Envelope.DataKind == BluetoothRadioHealth.DataKind),
            "no DATA frame may precede the session's snapshot");
    }

    [Fact]
    public async Task A_degraded_radio_is_republished_after_every_new_snapshot()
    {
        await using var gateway = new MockWorkloadGateway();
        await StartWorkerAsync(gateway, TimeSpan.FromHours(1));
        await AsyncWait.UntilAsync(() => Radio(gateway).Any(r => r.Status == BluetoothRadioHealth.Online),
            "a scanning adapter reports its radio online on the session");

        _adapterClient.HoldNextStart();
        _adapterClient.LoseScan("the Bluetooth adapter disappeared from BlueZ");
        await AsyncWait.UntilAsync(() => Radio(gateway).Any(r => r.Status == BluetoothRadioHealth.Degraded),
            "the lost scan reaches the plugin");

        var connectionsBefore = gateway.Recorder.ConnectionCount;
        await gateway.ForceDisconnectAsync();
        await AdvanceUntilAsync(
            () => gateway.Recorder.ConnectionCount > connectionsBefore && gateway.Recorder.Snapshots().Count >= 2,
            "the session reconnects and pushes a new snapshot");

        await AsyncWait.UntilAsync(
            () =>
            {
                var frames = gateway.Recorder.Frames.ToList();
                var lastSnapshot = frames.FindLastIndex(f => f.Type == SessionFrameType.Snapshot);
                return frames.Skip(lastSnapshot + 1).Any(f =>
                    f.Envelope.DataKind == BluetoothRadioHealth.DataKind
                    && f.Envelope.Payload!.Value.Deserialize(AdapterJsonContext.Default.BluetoothRadioHealth)!.Status == BluetoothRadioHealth.Degraded);
            },
            "a new session must learn the degraded radio from the frame sent right after its snapshot, not from the periodic loop");
    }

    [Fact]
    public async Task The_radio_state_is_republished_on_the_health_interval()
    {
        await using var gateway = new MockWorkloadGateway();
        await StartWorkerAsync(gateway, TimeSpan.FromMilliseconds(50));

        await AsyncWait.UntilAsync(
            () => Radio(gateway).Any(r => r.Status == BluetoothRadioHealth.Online),
            "the radio state turns online once discovery runs");
        var firstOnline = Radio(gateway).FindIndex(r => r.Status == BluetoothRadioHealth.Online);

        await AsyncWait.UntilAsync(() => Radio(gateway).Count > firstOnline + 2, "the radio state is repeated on the health interval");
        Radio(gateway).Skip(firstOnline).Should().NotBeEmpty().And.OnlyContain(r => r.Status == BluetoothRadioHealth.Online && r.LastError == null);
    }

    [Fact]
    public async Task Health_is_degraded_until_the_first_discovery_start_succeeds()
    {
        await using var gateway = new MockWorkloadGateway();
        var firstStart = _adapterClient.HoldNextStart();
        await StartWorkerAsync(gateway);

        await AsyncWait.UntilAsync(
            () => Health(gateway).Count >= 3,
            "health keeps being published while the first discovery start is pending");
        Health(gateway).Should().NotBeEmpty().And.OnlyContain(
            h => h.Status == AdapterStatus.Degraded && h.LastErrorMessage == BluetoothWorker.DiscoveryStartingReason,
            "an adapter whose first discovery start has not returned is not scanning yet");

        firstStart.SetResult();

        await AsyncWait.UntilAsync(
            () => Health(gateway).Any(h => h.Status == AdapterStatus.Online),
            "health turns Online once the first start succeeds");
    }

    [Fact]
    public async Task Stopping_the_worker_leaves_discovery_stopped()
    {
        await using var gateway = new MockWorkloadGateway();
        _adapterClient.FailNextStarts(1, "No Bluetooth adapter found");
        await StartWorkerAsync(gateway);
        await AsyncWait.UntilAsync(() => _adapterClient.StartCalls == 1, "the first start was attempted");
        _adapterClient.OnStop = () => _time.Advance(TimeSpan.FromMinutes(1));

        await _worker!.StopAsync(CancellationToken.None);

        _adapterClient.Calls.Last().Should().Be("stop", "nothing may start discovery again once the worker has stopped it");
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(5, 16)]
    [InlineData(6, 30)]
    [InlineData(1000, 30)]
    public void The_retry_delay_doubles_per_consecutive_failure_up_to_a_cap(int failures, int expectedSeconds)
    {
        BluetoothWorker.ScanRetryDelay(failures).Should().Be(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Fact]
    public void Powering_the_adapter_off_is_a_lost_scan_and_other_property_changes_are_not()
    {
        BlueZScanLoss.FromAdapterProperties(BlePropertyChanges.ForProperty("Powered", false)).Should().NotBeNull();
        BlueZScanLoss.FromAdapterProperties(BlePropertyChanges.ForProperty("Powered", true)).Should().BeNull();
        BlueZScanLoss.FromAdapterProperties(BlePropertyChanges.ForProperty("Discovering", false)).Should().BeNull(
            "BlueZ restarts discovery itself while a client stays registered on a powered adapter");
    }

    [Fact]
    public void Removing_the_scanning_adapter_is_a_lost_scan_and_removing_a_device_is_not()
    {
        BlueZScanLoss.FromInterfacesRemoved("/org/bluez/hci0", "/org/bluez/hci0", [BlueZScanLoss.AdapterInterface]).Should().NotBeNull();
        BlueZScanLoss.FromInterfacesRemoved("/org/bluez/hci0", "/org/bluez/hci1", [BlueZScanLoss.AdapterInterface]).Should().BeNull();
        BlueZScanLoss.FromInterfacesRemoved("/org/bluez/hci0", "/org/bluez/hci0/dev_AA_BB", [BlueZScanLoss.DeviceInterface]).Should().BeNull();
    }

    [Fact]
    public void Bluetoothd_leaving_the_bus_is_a_lost_scan()
    {
        BlueZScanLoss.FromServiceOwner(null).Should().NotBeNull();
        BlueZScanLoss.FromServiceOwner(":1.7").Should().BeNull();
    }

    private async Task StartWorkerAsync(MockWorkloadGateway gateway, TimeSpan? healthInterval = null)
    {
        var options = Options.Create(new BluetoothAdapterOptions
        {
            GatewayUrl = $"ws://in-memory/ws/workloads/{_instance}",
            WorkloadToken = "rwt_bt",
            InstanceId = _instance.ToString(),
            SpecHash = "sha256:bt",
            AppVersion = "1.0.0",
            BleDiscoveryEnabled = false,
            HealthPublishInterval = healthInterval ?? TimeSpan.FromMilliseconds(50)
        });

        _worker = new BluetoothWorker(
            NullLogger<BluetoothWorker>.Instance,
            options,
            _adapterClient,
            new BleAdvertisementParser(Array.Empty<IBleDecoder>(), CreateBluetoothMetrics()),
            new InMemoryBindkeyStore(),
            _devices.Open(),
            new AdapterSecretEncryptor(),
            transportFactory: gateway,
            timeProvider: _time);

        await _worker.StartAsync(CancellationToken.None);
        await AsyncWait.UntilAsync(() => gateway.CurrentSession?.IsEstablished == true, "session established");
    }

    private async Task AdvanceUntilAsync(Func<bool> condition, string because) =>
        await AsyncWait.UntilAsync(() =>
        {
            if (condition()) return true;
            _time.Advance(TimeSpan.FromSeconds(1));
            return false;
        }, because);

    private static List<BluetoothRadioHealth> Radio(MockWorkloadGateway gateway) =>
        gateway.Recorder.FramesOfType(SessionFrameType.Data)
            .Where(f => f.Envelope.DataKind == BluetoothRadioHealth.DataKind)
            .Select(f => f.Envelope.Payload!.Value.Deserialize(AdapterJsonContext.Default.BluetoothRadioHealth)!)
            .ToList();

    private static List<AdapterHealthMessage> Health(MockWorkloadGateway gateway) =>
        gateway.Recorder.FramesOfType(SessionFrameType.Data)
            .Where(f => f.Envelope.DataKind == SessionDataKinds.Health)
            .Select(f => SessionProtocol.TryReadPayload<AdapterHealthMessage>(f.Envelope).Payload)
            .Where(h => h is not null)
            .Select(h => h!)
            .ToList();

    private static BluetoothMetrics CreateBluetoothMetrics()
    {
        var meterFactory = Substitute.For<IMeterFactory>();
        meterFactory.Create(Arg.Any<MeterOptions>()).Returns(new Meter("Reeve.Adapters.Bluetooth.Tests.Scan"));
        return new BluetoothMetrics(meterFactory);
    }

    public async ValueTask DisposeAsync()
    {
        if (_worker is not null)
        {
            try { await _worker.StopAsync(CancellationToken.None); }
            catch { }
            _worker.Dispose();
        }

        _devices.Dispose();
    }

    private sealed class ScriptedAdapterClient : IBluetoothAdapterClient
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _calls = new();
        private int _startCalls;
        private int _failuresLeft;
        private string _failure = string.Empty;
        private TaskCompletionSource? _heldStart;

        public event EventHandler<BleSighting>? AdvertisementReceived { add { } remove { } }

        public event EventHandler<string>? ScanLost;

        public int StartCalls => Volatile.Read(ref _startCalls);

        public IReadOnlyCollection<string> Calls => _calls.ToArray();

        public Action? OnStop { get; set; }

        public TaskCompletionSource HoldNextStart()
        {
            _heldStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _heldStart;
        }

        public void FailNextStarts(int count, string message)
        {
            _failuresLeft = count;
            _failure = message;
        }

        public void LoseScan(string reason) => ScanLost?.Invoke(this, reason);

        public Task StartDiscoveryAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _startCalls);
            _calls.Enqueue("start");
            if (Interlocked.Exchange(ref _heldStart, null) is { } held)
            {
                return held.Task.WaitAsync(ct);
            }

            return Interlocked.Decrement(ref _failuresLeft) >= 0
                ? Task.FromException(new InvalidOperationException(_failure))
                : Task.CompletedTask;
        }

        public Task StopDiscoveryAsync(CancellationToken ct)
        {
            _calls.Enqueue("stop");
            OnStop?.Invoke();
            return Task.CompletedTask;
        }
    }
}
