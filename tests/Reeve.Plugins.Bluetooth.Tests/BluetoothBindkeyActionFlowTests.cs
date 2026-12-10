using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Xunit;

namespace Reeve.Plugins.Bluetooth.Tests;

public sealed class BluetoothBindkeyActionFlowTests
{
    private const string Mac = "A4:C1:38:12:34:56";
    private const string ValidKey = "00112233445566778899aabbccddeeff";

    private readonly BluetoothTestHostServices _host = new();
    private readonly Guid _instanceId = Guid.NewGuid();
    private readonly BluetoothPlugin _plugin;

    public BluetoothBindkeyActionFlowTests()
    {
        _plugin = new BluetoothPlugin(_instanceId, _host);
    }

    [Fact]
    public void Plugin_ExposesSetAndRemoveBindkeyFlows()
    {
        var ids = _plugin.InstanceActionFlows.Select(f => f.ActionId).ToArray();
        ids.Should().Contain("set-bindkey").And.Contain("remove-bindkey");
        SetFlow().Label.ToLowerInvariant().Should().Contain("bindkey");
    }

    [Fact]
    public void SetFlow_StartStep_IsInfoMessage()
    {
        SetFlow().StartStep.Mode.Should().Be(ConfigFlowStepMode.InfoMessage);
        SetFlow().StartStep.Id.Should().Be("set-bindkey-intro");
    }

    [Fact]
    public async Task Set_Intro_AdvancesToForm_WithMacAndSensitiveBindkeyFields()
    {
        var result = await SetFlow().SubmitAsync("set-bindkey-intro", Empty(), Context(), CancellationToken.None);

        var next = result.Should().BeOfType<ConfigFlowResult.NextStep>().Subject;
        next.Step.Id.Should().Be("set-bindkey-form");
        next.Step.Mode.Should().Be(ConfigFlowStepMode.Form);

        var mac = next.Step.Fields!.Should().Contain(f => f.Name == "ExternalId").Which;
        mac.Required.Should().BeTrue();

        var key = next.Step.Fields!.Should().Contain(f => f.Name == "Bindkey").Which;
        key.Required.Should().BeTrue();
        key.Sensitive.Should().BeTrue("the bindkey is crypto material and must be a sensitive field");
        key.Type.Should().Be(PluginConfigFieldType.Password);
    }

    [Fact]
    public async Task Set_Intro_ListsDiscoveredDevices_InFieldDescription()
    {
        SeedDevice(Mac, "Bathroom thermometer");

        var result = await SetFlow().SubmitAsync("set-bindkey-intro", Empty(), Context(), CancellationToken.None);

        var field = result.Should().BeOfType<ConfigFlowResult.NextStep>()
            .Subject.Step.Fields!.Single(f => f.Name == "ExternalId");
        field.Description.Should().Contain(Mac).And.Contain("Bathroom thermometer");
        field.DefaultValue.Should().Be(Mac, "a single discovered device is pre-selected");
    }

    [Fact]
    public async Task Set_Form_BlankMac_ReturnsRetry()
    {
        var result = await SetFlow().SubmitAsync(
            "set-bindkey-form", Answers(("ExternalId", ""), ("Bindkey", ValidKey)), Context(), CancellationToken.None);
        result.Should().BeOfType<ConfigFlowResult.Retry>();
    }

    [Fact]
    public async Task Set_Form_InvalidMac_ReturnsRetry()
    {
        var result = await SetFlow().SubmitAsync(
            "set-bindkey-form", Answers(("ExternalId", "not-a-mac"), ("Bindkey", ValidKey)), Context(), CancellationToken.None);
        result.Should().BeOfType<ConfigFlowResult.Retry>()
            .Which.Message.ToLowerInvariant().Should().Contain("mac");
    }

    [Theory]
    [InlineData("tooshort")]
    [InlineData("00112233445566778899aabbccddeef")]
    [InlineData("00112233445566778899aabbccddeeffAA")]
    [InlineData("zz112233445566778899aabbccddeeff")]
    public async Task Set_Form_InvalidBindkey_ReturnsRetry(string badKey)
    {
        var result = await SetFlow().SubmitAsync(
            "set-bindkey-form", Answers(("ExternalId", Mac), ("Bindkey", badKey)), Context(), CancellationToken.None);
        result.Should().BeOfType<ConfigFlowResult.Retry>()
            .Which.Message.ToLowerInvariant().Should().ContainAny("bindkey", "32", "16 bytes");
    }

    private async Task<FakeWorkloadCommandSender> AdapterHeardTheDeviceAsync(WorkloadCommandDispatch? dispatch = null)
    {
        var sender = new FakeWorkloadCommandSender();
        if (dispatch is { } next) sender.NextResult = next;
        _host.With<IWorkloadCommandSender>(sender);
        await _plugin.StartAsync(CancellationToken.None);
        await _plugin.IngestDeviceStateAsync(
            BleState.WithAdapterKey(Mac, new AdapterSecretEncryptor().PublicKeyHex, ("temperature", 21.5)));
        return sender;
    }

    [Fact]
    public async Task Set_Form_ValidInput_PersistsBindkey_AndFinishes()
    {
        await AdapterHeardTheDeviceAsync();
        var result = await SetFlow().SubmitAsync(
            "set-bindkey-form",
            Answers(("ExternalId", "a4:c1:38:12:34:56"), ("Bindkey", ValidKey)),
            Context(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Finish>()
            .Which.FinalConfig["Success"].Should().Be(true);

        _host.ObjectStorageFake.Keys.Should().Contain($"bindkey/{Mac.Replace(':', '_')}");
        var bytes = await _host.ObjectStorageFake.GetBytesAsync($"bindkey/{Mac.Replace(':', '_')}");
        Encoding.UTF8.GetString(bytes!).Should().Be(ValidKey.ToLowerInvariant());
        _host.ObjectStorageFake.GetSensitiveFlag($"bindkey/{Mac.Replace(':', '_')}").Should().BeTrue();
    }

    [Fact]
    public async Task Set_Form_ValidInput_DoesNotLeakBindkey_InFinishPayload()
    {
        await AdapterHeardTheDeviceAsync();
        var result = await SetFlow().SubmitAsync(
            "set-bindkey-form", Answers(("ExternalId", Mac), ("Bindkey", ValidKey)), Context(), CancellationToken.None);

        var finish = result.Should().BeOfType<ConfigFlowResult.Finish>().Subject;
        foreach (var value in finish.FinalConfig.Values)
        {
            value?.ToString().Should().NotContain(ValidKey, "the bindkey is a secret and must never be echoed back");
        }
    }

    [Theory]
    [InlineData(WorkloadCommandDispatchOutcome.NoTarget)]
    [InlineData(WorkloadCommandDispatchOutcome.PartialDelivered)]
    [InlineData(WorkloadCommandDispatchOutcome.SendFailed)]
    public async Task Set_Form_ReportsAnError_WhenTheAdapterDidNotReceiveTheKey(WorkloadCommandDispatchOutcome outcome)
    {
        await AdapterHeardTheDeviceAsync(new WorkloadCommandDispatch(outcome, 2, 1, 1));

        var result = await SetFlow().SubmitAsync(
            "set-bindkey-form", Answers(("ExternalId", Mac), ("Bindkey", ValidKey)), Context(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Error>("no later delivery is promised for an adapter that kept its key")
            .Which.Message.Should().NotContain(ValidKey);
        _host.ObjectStorageFake.Keys.Should().Contain($"bindkey/{Mac.Replace(':', '_')}");
    }

    [Fact]
    public async Task Set_Form_ReportsAnError_WhenTheDeviceWasNotHeard()
    {
        _host.With<IWorkloadCommandSender>(new FakeWorkloadCommandSender());
        await _plugin.StartAsync(CancellationToken.None);

        var result = await SetFlow().SubmitAsync(
            "set-bindkey-form", Answers(("ExternalId", Mac), ("Bindkey", ValidKey)), Context(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Error>();
        _host.ObjectStorageFake.Keys.Should().Contain($"bindkey/{Mac.Replace(':', '_')}");
    }

    [Fact]
    public async Task Set_Form_ReportsAnError_WithoutACommandChannel()
    {
        await _plugin.StartAsync(CancellationToken.None);

        var result = await SetFlow().SubmitAsync(
            "set-bindkey-form", Answers(("ExternalId", Mac), ("Bindkey", ValidKey)), Context(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Error>();
    }

    [Fact]
    public async Task Set_UnknownStep_ReturnsError()
    {
        var result = await SetFlow().SubmitAsync("nope", Empty(), Context(), CancellationToken.None);
        result.Should().BeOfType<ConfigFlowResult.Error>();
    }

    [Fact]
    public async Task Remove_Form_ValidMac_DeletesBindkey_AndFinishes_WhenTheAdapterTookTheRemoval()
    {
        var sender = new FakeWorkloadCommandSender();
        _host.With<IWorkloadCommandSender>(sender);
        await _plugin.StartAsync(CancellationToken.None);
        await _plugin.PersistBindkeyAsync(Mac, ValidKey, CancellationToken.None);

        var result = await RemoveFlow().SubmitAsync(
            "remove-bindkey-form", Answers(("ExternalId", Mac)), Context(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Finish>().Which.FinalConfig["Success"].Should().Be(true);
        _host.ObjectStorageFake.Keys.Should().NotContain($"bindkey/{Mac.Replace(':', '_')}");
        sender.LastConfigureCiphertext(Mac).Should().Be((true, (string?)null));
    }

    [Theory]
    [InlineData(WorkloadCommandDispatchOutcome.NoTarget)]
    [InlineData(WorkloadCommandDispatchOutcome.PartialDelivered)]
    [InlineData(WorkloadCommandDispatchOutcome.SendFailed)]
    public async Task Remove_Form_ReportsAnError_WhenTheAdapterDidNotTakeTheRemoval(WorkloadCommandDispatchOutcome outcome)
    {
        var sender = new FakeWorkloadCommandSender { NextResult = new WorkloadCommandDispatch(outcome, 2, 1, 1) };
        _host.With<IWorkloadCommandSender>(sender);
        await _plugin.StartAsync(CancellationToken.None);
        await _plugin.PersistBindkeyAsync(Mac, ValidKey, CancellationToken.None);

        var result = await RemoveFlow().SubmitAsync(
            "remove-bindkey-form", Answers(("ExternalId", Mac)), Context(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Error>("the adapter still decodes the device");
        _host.ObjectStorageFake.Keys.Should().NotContain($"bindkey/{Mac.Replace(':', '_')}");
    }

    [Fact]
    public async Task Remove_Form_ReportsAnError_WithoutACommandChannel()
    {
        await _plugin.StartAsync(CancellationToken.None);

        var result = await RemoveFlow().SubmitAsync(
            "remove-bindkey-form", Answers(("ExternalId", Mac)), Context(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Error>();
    }

    [Fact]
    public void RemoveFlow_StartStep_IsInfoMessage()
    {
        RemoveFlow().StartStep.Mode.Should().Be(ConfigFlowStepMode.InfoMessage);
        RemoveFlow().StartStep.Id.Should().Be("remove-bindkey-intro");
    }

    [Fact]
    public async Task Remove_Intro_AdvancesToForm_WithAMacField()
    {
        var result = await RemoveFlow().SubmitAsync("remove-bindkey-intro", Empty(), Context(), CancellationToken.None);

        var next = result.Should().BeOfType<ConfigFlowResult.NextStep>().Subject;
        next.Step.Id.Should().Be("remove-bindkey-form");
        var field = next.Step.Fields!.Single(f => f.Name == "ExternalId");
        field.Required.Should().BeTrue();
        field.DefaultValue.Should().BeNull();
        field.Description.Should().Contain("no BLE devices discovered yet");
    }

    [Fact]
    public async Task Remove_Intro_ListsDiscoveredDevices_AndPreselectsTheOnlyOne()
    {
        SeedDevice(Mac, "Bathroom thermometer");

        var result = await RemoveFlow().SubmitAsync("remove-bindkey-intro", Empty(), Context(), CancellationToken.None);

        var field = result.Should().BeOfType<ConfigFlowResult.NextStep>().Subject.Step.Fields!.Single(f => f.Name == "ExternalId");
        field.Description.Should().Contain(Mac).And.Contain("Bathroom thermometer");
        field.DefaultValue.Should().Be(Mac);
    }

    [Fact]
    public async Task Remove_Form_InvalidMac_ReturnsRetry()
    {
        var result = await RemoveFlow().SubmitAsync(
            "remove-bindkey-form", Answers(("ExternalId", "not-a-mac")), Context(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Retry>();
    }

    [Fact]
    public async Task Remove_Form_NamesTheDiscoveredDevice_WhenTheAdapterTookTheRemoval()
    {
        SeedDevice(Mac, "Bathroom thermometer");
        _host.With<IWorkloadCommandSender>(new FakeWorkloadCommandSender());
        await _plugin.StartAsync(CancellationToken.None);

        var result = await RemoveFlow().SubmitAsync(
            "remove-bindkey-form", Answers(("ExternalId", Mac.ToLowerInvariant())), Context(), CancellationToken.None);

        var config = result.Should().BeOfType<ConfigFlowResult.Finish>().Subject.FinalConfig;
        config["ExternalId"].Should().Be(Mac);
        ((string)config["Description"]!).Should().Contain("Bathroom thermometer");
    }

    [Fact]
    public async Task Remove_UnknownStep_ReturnsError()
    {
        var result = await RemoveFlow().SubmitAsync("nope", Empty(), Context(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Error>();
    }

    [Fact]
    public void Plugin_ExposesBindkeysView_AndNavEntry()
    {
        _plugin.Views.Should().Contain(v => v.ViewId == "bindkeys");
        _plugin.NavigationEntries.Should().Contain(n => n.ViewId == "bindkeys");
    }

    [Fact]
    public async Task BuildView_UnknownId_ReturnsNull()
    {
        (await _plugin.BuildViewAsync("does-not-exist", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task BuildView_NoDevices_ReturnsMarkdown_WithHint()
    {
        var content = await _plugin.BuildViewAsync("bindkeys", CancellationToken.None);
        content!.ComponentKind.Should().Be("Markdown");
        content.Payload.ToLowerInvariant().Should().Contain("no ble devices");
    }

    [Fact]
    public async Task BuildView_ListsDevices_AndBindkeyPresence()
    {
        SeedDevice(Mac, "Bathroom thermometer");
        SeedDevice("A4:C1:38:00:00:02", "Living room thermometer");
        await _plugin.PersistBindkeyAsync(Mac, ValidKey, CancellationToken.None);

        var content = await _plugin.BuildViewAsync("bindkeys", CancellationToken.None);

        content!.ComponentKind.Should().Be("Markdown");
        content.Payload.Should().Contain(Mac).And.Contain("A4:C1:38:00:00:02");
        content.Payload.Should().Contain("Bathroom thermometer").And.Contain("Living room thermometer");
        content.Payload.Should().Contain("set").And.Contain("not set");
        content.Payload.Should().NotContain(ValidKey, "the view must never render the bindkey itself");
    }

    private IInstanceActionFlow SetFlow() => _plugin.InstanceActionFlows.Single(f => f.ActionId == "set-bindkey");
    private IInstanceActionFlow RemoveFlow() => _plugin.InstanceActionFlows.Single(f => f.ActionId == "remove-bindkey");

    private static Dictionary<string, object?> Empty() => new();

    private static Dictionary<string, object?> Answers(params (string k, object? v)[] kv)
    {
        var d = new Dictionary<string, object?>();
        foreach (var (k, v) in kv) d[k] = v;
        return d;
    }

    private InstanceActionContext Context() => new()
    {
        FlowId = "test-flow",
        UserId = Guid.NewGuid(),
        PluginInstanceId = _instanceId,
        ActionId = "set-bindkey",
        PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
        HostServices = _host,
    };

    private void SeedDevice(string mac, string friendly)
    {
        var field = typeof(BluetoothPlugin).GetField("_deviceRegistry", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var reg = (ConcurrentDictionary<string, TypedDiscoveredDevice>)field.GetValue(_plugin)!;
        reg[mac] = new DiscoveredUnknownDevice(mac, friendly, null);
    }
}
