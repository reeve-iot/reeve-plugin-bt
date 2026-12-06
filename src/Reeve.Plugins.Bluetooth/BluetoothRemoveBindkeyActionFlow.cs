using System.Text.RegularExpressions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Plugins.Bluetooth;

public sealed partial class BluetoothRemoveBindkeyActionFlow : IInstanceActionFlow
{
    internal const string StepIntro = "remove-bindkey-intro";
    internal const string StepForm = "remove-bindkey-form";
    internal const string FieldExternalId = "ExternalId";

    [GeneratedRegex("^([0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex MacRegex();

    private readonly BluetoothPlugin _plugin;

    public BluetoothRemoveBindkeyActionFlow(BluetoothPlugin plugin) => _plugin = plugin;

    public string ActionId => "remove-bindkey";

    public string Label => "Remove device bindkey";

    public ConfigFlowStep StartStep => ConfigFlowStep.InfoMessage(
        StepIntro,
        "Remove a device bindkey",
        "Clears the stored bindkey for a device. The adapter will no longer be able to decode its " +
        "encrypted readings until a new bindkey is set. Continue to pick the device.");

    public Task<ConfigFlowResult> SubmitAsync(
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        InstanceActionContext context,
        CancellationToken cancellationToken)
    {
        return stepId switch
        {
            StepIntro => Task.FromResult<ConfigFlowResult>(HandleIntro()),
            StepForm => HandleFormAsync(answers, context, cancellationToken),
            _ => Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Error($"Unknown action flow step '{stepId}'.")),
        };
    }

    private ConfigFlowResult.NextStep HandleIntro()
    {
        var devices = _plugin.DiscoveredDevices;
        var listing = devices.Count == 0
            ? "(no BLE devices discovered yet — enter the MAC manually)"
            : string.Join("\n", devices.Select(kv => $"• {BluetoothDisplayText.Plain(kv.Value.FriendlyName)} — {BluetoothDisplayText.Plain(kv.Key)}"));

        var externalIdField = new PluginConfigField(
            FieldExternalId,
            "Device MAC address",
            PluginConfigFieldType.Text,
            Required: true,
            Sensitive: false,
            DefaultValue: devices.Count == 1 ? devices.Keys.First() : null,
            Description: "The BLE MAC address whose bindkey to remove.\nDiscovered devices:\n" + listing);

        return new ConfigFlowResult.NextStep(
            ConfigFlowStep.Form(
                StepForm,
                "Select the device",
                new[] { externalIdField }));
    }

    private async Task<ConfigFlowResult> HandleFormAsync(
        IReadOnlyDictionary<string, object?> answers,
        InstanceActionContext context,
        CancellationToken ct)
    {
        var externalIdRaw = answers.TryGetValue(FieldExternalId, out var eid) ? eid?.ToString()?.Trim() : null;
        if (string.IsNullOrWhiteSpace(externalIdRaw) || !MacRegex().IsMatch(externalIdRaw))
        {
            return new ConfigFlowResult.Retry("Enter a valid device MAC address (e.g. A4:C1:38:12:34:56).");
        }

        var externalId = externalIdRaw.ToUpperInvariant();

        BluetoothBindkeyDispatchResult dispatch;
        try
        {
            await _plugin.DeletePersistedBindkeyAsync(externalId, ct);
            dispatch = await _plugin.NotifyBindkeyRemovedAsync(externalId, ct);

            await context.HostServices.AuditSink.WriteAsync(
                "BluetoothBindkeyCleared",
                "Device",
                actorUserId: context.UserId,
                metadata: new { externalId, dispatch = dispatch.Outcome.ToString() },
                cancellationToken: ct);
        }
        catch (Exception ex)
        {
            return new ConfigFlowResult.Error($"Removing the bindkey failed: {ex.Message}");
        }

        var friendly = _plugin.DiscoveredDevices.TryGetValue(externalId, out var dev) && BluetoothDisplayText.Plain(dev.FriendlyName) is { Length: > 0 } name
            ? name
            : externalId;
        if (dispatch.Outcome != BluetoothBindkeyDispatchOutcome.Delivered)
        {
            return new ConfigFlowResult.Error(
                $"The stored bindkey for {friendly} was deleted, but {DescribeUndelivered(dispatch)} " +
                "That adapter keeps decoding the device until the removal is run again while it is online.");
        }

        return new ConfigFlowResult.Finish(new Dictionary<string, object?>
        {
            ["Success"] = true,
            ["ExternalId"] = externalId,
            ["Description"] = $"Bindkey removed for {friendly}. The BLE adapter no longer decodes its encrypted readings.",
        });
    }

    private static string DescribeUndelivered(BluetoothBindkeyDispatchResult dispatch) => dispatch.Outcome switch
    {
        BluetoothBindkeyDispatchOutcome.PartiallyDelivered =>
            $"{dispatch.Failed} of {dispatch.Matched} BLE adapter instance(s) did not take the removal.",
        BluetoothBindkeyDispatchOutcome.NoAdapterOnline =>
            "no BLE adapter is online, so the adapter still holds the key.",
        BluetoothBindkeyDispatchOutcome.NoCommandChannel =>
            "this plugin can't reach the adapter (missing the workloads.command grant), so the adapter still holds the key.",
        _ =>
            "sending the removal to the BLE adapter failed, so the adapter still holds the key.",
    };
}
