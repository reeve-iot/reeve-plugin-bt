using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.Bluetooth.Tests;

public sealed class BluetoothPluginSessionCommandTests
{
    private const string Mac = "A4:C1:38:12:34:56";
    private const string BindkeyHex = "00112233445566778899aabbccddeeff";

    private readonly BluetoothTestHostServices _host = new();
    private readonly FakeWorkloadCommandSender _sender = new();
    private readonly BluetoothPlugin _plugin;

    public BluetoothPluginSessionCommandTests()
    {
        _host.With<IWorkloadCommandSender>(_sender);
        _plugin = new BluetoothPlugin(Guid.NewGuid(), _host);
    }

    private async Task SeenWithAdapterKeyAsync(string mac, string adapterPubKeyHex)
    {
        await _plugin.StartAsync(CancellationToken.None);
        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(mac, adapterPubKeyHex, ("temperature", 21.5)));
    }

    [Fact]
    public async Task DeviceCommand_IsRefused_AndNothingIsSent()
    {
        await _plugin.StartAsync(CancellationToken.None);

        var send = () => _plugin.SendDeviceCommandAsync(Mac, "set", "{\"on\":true}", CancellationToken.None);

        await send.Should().ThrowAsync<NotSupportedException>("a command that did not go out must not report success");
        _sender.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task NotifyBindkeyUpdated_DispatchesConfigure_ToTheBleAdapterWorkload_ViaTheFacade()
    {
        var adapter = new AdapterSecretEncryptor();
        await SeenWithAdapterKeyAsync(Mac, adapter.PublicKeyHex);

        var result = await _plugin.NotifyBindkeyUpdatedAsync(Mac, BindkeyHex, CancellationToken.None);

        result.Outcome.Should().Be(BluetoothBindkeyDispatchOutcome.Delivered);
        result.Applied.Should().BeTrue();

        _sender.Sent.Should().ContainSingle();
        var sent = _sender.Sent[0];
        sent.WorkloadId.Should().Be(BluetoothPlugin.BleAdapterWorkloadId,
            "the plugin passes ONLY its logical workload id; the facade fans out to all online instances");
        sent.Command.CommandKind.Should().Be("configure");
    }

    [Fact]
    public async Task NotifyBindkeyUpdated_SealsTheBindkey_ToTheAdaptersPublicKey_NeverPlaintext()
    {
        var adapter = new AdapterSecretEncryptor();
        await SeenWithAdapterKeyAsync(Mac, adapter.PublicKeyHex);

        await _plugin.NotifyBindkeyUpdatedAsync(Mac, BindkeyHex, CancellationToken.None);

        var (found, ciphertext) = _sender.LastConfigureCiphertext(Mac);
        found.Should().BeTrue();
        ciphertext.Should().NotBeNullOrEmpty();
        ciphertext.Should().NotBe(BindkeyHex, "the bindkey must be sealed, never sent as plaintext");

        adapter.Decrypt(ciphertext!).Should().Be(BindkeyHex,
            "the ciphertext must decrypt back to the original bindkey with the adapter's private key");
    }

    [Fact]
    public async Task NotifyBindkeyUpdated_WhenAdapterKeyUnknown_DoesNotSendPlaintext_NorSilentlyNoOp()
    {
        await _plugin.StartAsync(CancellationToken.None);

        var result = await _plugin.NotifyBindkeyUpdatedAsync("BB:BB:BB:BB:BB:BB", BindkeyHex, CancellationToken.None);

        result.Outcome.Should().Be(BluetoothBindkeyDispatchOutcome.AdapterKeyUnknown,
            "provisioning must report an honest deferral, not silently succeed");
        result.Applied.Should().BeFalse();
        _sender.Sent.Should().BeEmpty("nothing may be sent to the adapter without its public key — never plaintext");
    }

    [Fact]
    public async Task NotifyBindkeyUpdated_WhenNoCommandChannel_ReportsHonestly()
    {
        var host = new BluetoothTestHostServices();
        var plugin = new BluetoothPlugin(Guid.NewGuid(), host);
        await plugin.StartAsync(CancellationToken.None);

        var result = await plugin.NotifyBindkeyUpdatedAsync(Mac, BindkeyHex, CancellationToken.None);
        result.Outcome.Should().Be(BluetoothBindkeyDispatchOutcome.NoCommandChannel);
    }

    [Fact]
    public async Task NotifyBindkeyUpdated_WhenNoAdapterOnline_MapsToNoAdapterOnline()
    {
        var adapter = new AdapterSecretEncryptor();
        await SeenWithAdapterKeyAsync(Mac, adapter.PublicKeyHex);
        _sender.NextResult = WorkloadCommandDispatch.NoTarget;

        var result = await _plugin.NotifyBindkeyUpdatedAsync(Mac, BindkeyHex, CancellationToken.None);
        result.Outcome.Should().Be(BluetoothBindkeyDispatchOutcome.NoAdapterOnline);
        result.Applied.Should().BeFalse();
    }

    [Fact]
    public async Task NotifyBindkeyRemoved_DispatchesConfigureWithNullCiphertext_NoKeyNeeded()
    {
        await _plugin.StartAsync(CancellationToken.None);

        var result = await _plugin.NotifyBindkeyRemovedAsync(Mac, CancellationToken.None);

        result.Outcome.Should().Be(BluetoothBindkeyDispatchOutcome.Delivered);
        var (found, ciphertext) = _sender.LastConfigureCiphertext(Mac);
        found.Should().BeTrue();
        ciphertext.Should().BeNull("a removal carries a null ciphertext (no encryption needed to clear a key)");
    }

    [Fact]
    public async Task GetHealth_FollowsTheAdaptersRadioHealth()
    {
        await _plugin.StartAsync(CancellationToken.None);
        var at = DateTimeOffset.UtcNow;

        await _plugin.IngestAdapterDataFrameAsync(BluetoothPlugin.RadioHealthDataKind, RadioHealth("degraded", "the Bluetooth adapter disappeared from BlueZ", at));
        var degraded = _plugin.GetHealth();
        await _plugin.IngestAdapterDataFrameAsync(BluetoothPlugin.RadioHealthDataKind, RadioHealth("online", null, at.AddSeconds(1)));

        degraded.Status.Should().Be(PluginHealthStatus.Degraded, "an adapter that is not scanning delivers no readings");
        degraded.Message.Should().Contain("the Bluetooth adapter disappeared from BlueZ");
        _plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task GetHealth_KeepsTheNewerRadioReport_WhenAnOlderOneArrivesLate()
    {
        await _plugin.StartAsync(CancellationToken.None);
        var at = DateTimeOffset.UtcNow;

        await _plugin.IngestAdapterDataFrameAsync(BluetoothPlugin.RadioHealthDataKind, RadioHealth("online", null, at));
        await _plugin.IngestAdapterDataFrameAsync(BluetoothPlugin.RadioHealthDataKind, RadioHealth("degraded", "stale", at.AddSeconds(-5)));

        _plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task UnreadableRadioHealth_IsDropped_WithoutThrowing()
    {
        await _plugin.StartAsync(CancellationToken.None);

        var ingest = () => _plugin.IngestAdapterDataFrameAsync(BluetoothPlugin.RadioHealthDataKind, "{\"status\":\"degraded\"}");

        await ingest.Should().NotThrowAsync("the data-frame ingestor runs on the session read loop");
        _plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    private static string RadioHealth(string status, string? lastError, DateTimeOffset at) =>
        System.Text.Json.JsonSerializer.Serialize(new { instanceId = "bt-1", status, lastError, timestamp = at });

    [Fact]
    public async Task GetHealth_WhenNoCommandChannel_IsDegraded()
    {
        var host = new BluetoothTestHostServices();
        var plugin = new BluetoothPlugin(Guid.NewGuid(), host);
        await plugin.StartAsync(CancellationToken.None);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
    }

    [Fact]
    public async Task AdaptersOnline_And_Picker_ComeFromIngestedStateFrames()
    {
        var adapterA = new AdapterSecretEncryptor();
        var adapterB = new AdapterSecretEncryptor();
        await _plugin.StartAsync(CancellationToken.None);

        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey("AA:AA:AA:AA:AA:01", adapterA.PublicKeyHex));
        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey("AA:AA:AA:AA:AA:02", adapterA.PublicKeyHex));
        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey("BB:BB:BB:BB:BB:01", adapterB.PublicKeyHex));

        _plugin.OnlineAdapterCount().Should().Be(2, "two DISTINCT adapter public keys were seen on the session");

        _plugin.DiscoveredDevices.Keys.Should().BeEquivalentTo(
            new[] { "AA:AA:AA:AA:AA:01", "AA:AA:AA:AA:AA:02", "BB:BB:BB:BB:BB:01" },
            "the bindkey picker lists every BLE device seen on the session");
    }

    [Fact]
    public async Task AdaptersOnlineGauge_ReportsOneSeriesPerInstance_AndEndsWhenTheInstanceStops()
    {
        var (first, firstId) = NewInstance();
        var (second, secondId) = NewInstance();
        var observed = new Dictionary<string, int>();
        var completed = new HashSet<object?>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if ((ReferenceEquals(instrument.Meter.Scope, first) || ReferenceEquals(instrument.Meter.Scope, second))
                && instrument.Name == BluetoothPlugin.AdaptersOnlineGaugeName)
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<int>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == BluetoothPlugin.InstanceIdTag)
                    observed[(string)tag.Value!] = value;
        });
        listener.MeasurementsCompleted = (instrument, _) => completed.Add(instrument.Meter.Scope);
        listener.Start();

        await first.StartAsync(CancellationToken.None);
        await second.StartAsync(CancellationToken.None);
        await first.IngestDeviceStateAsync(BleState.WithAdapterKey("AA:AA:AA:AA:AA:01", new AdapterSecretEncryptor().PublicKeyHex));
        await first.IngestDeviceStateAsync(BleState.WithAdapterKey("AA:AA:AA:AA:AA:02", new AdapterSecretEncryptor().PublicKeyHex));
        await second.IngestDeviceStateAsync(BleState.WithAdapterKey("BB:BB:BB:BB:BB:01", new AdapterSecretEncryptor().PublicKeyHex));
        listener.RecordObservableInstruments();

        observed.Should().BeEquivalentTo(new Dictionary<string, int>
        {
            [firstId.ToString()] = 2,
            [secondId.ToString()] = 1,
        }, "each instance reports its own adapters as its own series");

        await first.StopAsync(CancellationToken.None);

        completed.Should().Contain(first, "a stopped instance no longer reports adapters");
        completed.Should().NotContain(second);
        await second.StopAsync(CancellationToken.None);
    }

    private static (BluetoothPlugin Plugin, Guid InstanceId) NewInstance()
    {
        var host = new BluetoothTestHostServices()
            .With<IWorkloadCommandSender>(new FakeWorkloadCommandSender());
        var instanceId = Guid.NewGuid();
        return (new BluetoothPlugin(instanceId, host), instanceId);
    }
}
