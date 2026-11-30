using System.Text;
using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.Bluetooth.Tests;

public sealed class BluetoothBindkeyAutoRedispatchTests
{
    private const string Mac = "A4:C1:38:12:34:56";
    private const string BindkeyHex = "00112233445566778899aabbccddeeff";

    private readonly BluetoothTestHostServices _host = new();
    private readonly FakeWorkloadCommandSender _sender = new();
    private readonly BluetoothPlugin _plugin;
    private readonly AdapterSecretEncryptor _adapter = new();

    public BluetoothBindkeyAutoRedispatchTests()
    {
        _host.With<IWorkloadCommandSender>(_sender);
        _plugin = new BluetoothPlugin(Guid.NewGuid(), _host);
    }

    [Fact]
    public async Task AdapterKeyUnknown_ThenDeviceSeen_AutoResealsAndReDispatchesOnce()
    {
        await _plugin.StartAsync(CancellationToken.None);

        await _plugin.PersistBindkeyAsync(Mac, BindkeyHex, CancellationToken.None);
        var first = await _plugin.NotifyBindkeyUpdatedAsync(Mac, BindkeyHex, CancellationToken.None);
        first.Outcome.Should().Be(BluetoothBindkeyDispatchOutcome.AdapterKeyUnknown);
        _sender.Sent.Should().BeEmpty("nothing may be dispatched without the adapter's public key");

        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, _adapter.PublicKeyHex, ("temperature", 21.5)));

        _sender.Sent.Should().ContainSingle("the pending bindkey must be auto-re-dispatched exactly once when the adapter key first becomes known");
        var sent = _sender.Sent[0];
        sent.WorkloadId.Should().Be(BluetoothPlugin.BleAdapterWorkloadId);
        sent.Command.CommandKind.Should().Be("configure");

        var (found, ciphertext) = _sender.LastConfigureCiphertext(Mac);
        found.Should().BeTrue();
        ciphertext.Should().NotBeNullOrEmpty();
        ciphertext.Should().NotBe(BindkeyHex, "the auto-re-dispatch must seal the bindkey, never send it as plaintext");
        _adapter.Decrypt(ciphertext!).Should().Be(BindkeyHex,
            "the owning adapter must recover the exact bindkey from the auto-re-dispatched ciphertext");
    }

    [Fact]
    public async Task AutoReDispatch_DoesNotFireAgain_OnSubsequentStateFrames()
    {
        await _plugin.StartAsync(CancellationToken.None);
        await _plugin.PersistBindkeyAsync(Mac, BindkeyHex, CancellationToken.None);
        await _plugin.NotifyBindkeyUpdatedAsync(Mac, BindkeyHex, CancellationToken.None);

        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, _adapter.PublicKeyHex, ("temperature", 21.5)));
        _sender.Sent.Should().ContainSingle();

        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, _adapter.PublicKeyHex, ("temperature", 21.6)));
        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, _adapter.PublicKeyHex, ("temperature", 21.7)));

        _sender.Sent.Should().ContainSingle("a delivered bindkey is not re-dispatched on every state frame — only once on the unknown->known transition");
    }

    [Fact]
    public async Task DeliveredBindkey_IsNotReDispatched_OnLaterFrames()
    {
        await _plugin.StartAsync(CancellationToken.None);
        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, _adapter.PublicKeyHex, ("temperature", 21.5)));

        await _plugin.PersistBindkeyAsync(Mac, BindkeyHex, CancellationToken.None);
        var result = await _plugin.NotifyBindkeyUpdatedAsync(Mac, BindkeyHex, CancellationToken.None);
        result.Outcome.Should().Be(BluetoothBindkeyDispatchOutcome.Delivered);
        _sender.Sent.Should().ContainSingle();

        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, _adapter.PublicKeyHex, ("temperature", 22.0)));
        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, _adapter.PublicKeyHex, ("temperature", 22.1)));

        _sender.Sent.Should().ContainSingle("a bindkey delivered on the direct path leaves no pending marker to replay");
    }

    [Fact]
    public async Task NoAdapterOnline_ThenAdapterComesOnline_AutoReDispatchesOnce()
    {
        await _plugin.StartAsync(CancellationToken.None);
        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, _adapter.PublicKeyHex, ("temperature", 21.5)));

        _sender.NextResult = WorkloadCommandDispatch.NoTarget;
        await _plugin.PersistBindkeyAsync(Mac, BindkeyHex, CancellationToken.None);
        var deferred = await _plugin.NotifyBindkeyUpdatedAsync(Mac, BindkeyHex, CancellationToken.None);
        deferred.Outcome.Should().Be(BluetoothBindkeyDispatchOutcome.NoAdapterOnline);
        deferred.Applied.Should().BeFalse();
        var sentAfterDeferred = _sender.Sent.Count;

        _sender.NextResult = new WorkloadCommandDispatch(WorkloadCommandDispatchOutcome.Delivered, 1, 1, 0);
        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, _adapter.PublicKeyHex, ("temperature", 21.6)));

        _sender.Sent.Count.Should().Be(sentAfterDeferred + 1, "the pending bindkey is re-dispatched once the adapter is reachable");
        var (found, ciphertext) = _sender.LastConfigureCiphertext(Mac);
        found.Should().BeTrue();
        _adapter.Decrypt(ciphertext!).Should().Be(BindkeyHex);

        var sentAfterReplay = _sender.Sent.Count;
        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, _adapter.PublicKeyHex, ("temperature", 21.7)));
        _sender.Sent.Count.Should().Be(sentAfterReplay, "a delivered replay clears the pending marker; no further re-dispatch");
    }

    [Fact]
    public async Task RemovedBindkey_IsNotReDispatched_WhenDeviceReappears()
    {
        await _plugin.StartAsync(CancellationToken.None);
        await _plugin.PersistBindkeyAsync(Mac, BindkeyHex, CancellationToken.None);
        await _plugin.NotifyBindkeyUpdatedAsync(Mac, BindkeyHex, CancellationToken.None);

        await _plugin.DeletePersistedBindkeyAsync(Mac, CancellationToken.None);
        await _plugin.NotifyBindkeyRemovedAsync(Mac, CancellationToken.None);
        var sentAfterRemoval = _sender.Sent.Count;

        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, _adapter.PublicKeyHex, ("temperature", 21.5)));

        var (found, _) = _sender.LastSetConfigureFor(Mac);
        found.Should().BeFalse("a removed bindkey must not be auto-re-dispatched with a set ciphertext when the device reappears");
        _sender.Sent.Count.Should().Be(sentAfterRemoval, "no configure-with-key may be replayed after the key was removed");
    }

    [Fact]
    public async Task AdapterRestart_WithANewKey_GetsTheStoredBindkeyAgain_SealedToTheNewKey()
    {
        await _plugin.StartAsync(CancellationToken.None);
        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, _adapter.PublicKeyHex, ("temperature", 21.5)));
        await _plugin.PersistBindkeyAsync(Mac, BindkeyHex, CancellationToken.None);
        (await _plugin.NotifyBindkeyUpdatedAsync(Mac, BindkeyHex, CancellationToken.None)).Applied.Should().BeTrue();

        var restarted = new AdapterSecretEncryptor();
        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, restarted.PublicKeyHex, ("temperature", 21.6)));
        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, restarted.PublicKeyHex, ("temperature", 21.7)));

        _sender.Sent.Should().HaveCount(2, "the restarted adapter may have lost its store, so it gets the key once more");
        var (found, ciphertext) = _sender.LastSetConfigureFor(Mac);
        found.Should().BeTrue();
        restarted.Decrypt(ciphertext!).Should().Be(BindkeyHex);
    }

    [Fact]
    public async Task StateFrames_ReadStorageOnce_PerDeviceAndAdapterKey()
    {
        await _plugin.StartAsync(CancellationToken.None);

        for (var i = 0; i < 20; i++)
            await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, _adapter.PublicKeyHex, ("temperature", 20.0 + i)));

        _host.ObjectStorageFake.Reads.Should().Be(1, "a device with no stored key is looked up once, not per frame");
    }

    [Fact]
    public async Task FailedDelivery_IsRetriedOnTheNextFrame_UntilItApplies()
    {
        await _plugin.StartAsync(CancellationToken.None);
        await _plugin.PersistBindkeyAsync(Mac, BindkeyHex, CancellationToken.None);
        _sender.NextResult = WorkloadCommandDispatch.NoTarget;

        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, _adapter.PublicKeyHex, ("temperature", 21.5)));
        _sender.NextResult = new WorkloadCommandDispatch(WorkloadCommandDispatchOutcome.Delivered, 1, 1, 0);
        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, _adapter.PublicKeyHex, ("temperature", 21.6)));
        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, _adapter.PublicKeyHex, ("temperature", 21.7)));

        _sender.Sent.Should().HaveCount(2, "the failed dispatch is retried once and the delivered one is not repeated");
    }
}
