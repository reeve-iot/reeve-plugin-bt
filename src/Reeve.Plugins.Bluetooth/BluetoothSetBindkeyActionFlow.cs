using System.Text.RegularExpressions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Plugins.Bluetooth;

public sealed partial class BluetoothSetBindkeyActionFlow : IInstanceActionFlow
{
    internal const string StepIntro = "set-bindkey-intro";
    internal const string StepForm = "set-bindkey-form";
    internal const string FieldExternalId = "ExternalId";
    internal const string FieldBindkey = "Bindkey";

    [GeneratedRegex("^([0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex MacRegex();
    [GeneratedRegex("^[0-9A-Fa-f]{32}$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BindkeyRegex();

    private readonly BluetoothPlugin _plugin;

    public BluetoothSetBindkeyActionFlow(BluetoothPlugin plugin) => _plugin = plugin;

    public string ActionId => "set-bindkey";

    public string Label => "Set device bindkey";

    public ConfigFlowStep StartStep => ConfigFlowStep.InfoMessage(
        StepIntro,
        "Set a device bindkey",
        "Encrypted BLE sensors (e.g. Xiaomi LYWSD03MMC thermometers) broadcast their temperature and " +
        "humidity encrypted. To decode them, the adapter needs the device's 16-byte AES \"bindkey\", " +
        "which you obtain from the Xiaomi cloud (e.g. the Xiaomi-cloud-tokens-extractor). Continue to " +
        "enter the device MAC address and its bindkey.");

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
            Description: "The BLE MAC address (e.g. A4:C1:38:12:34:56).\nDiscovered devices:\n" + listing);

        var bindkeyField = new PluginConfigField(
            FieldBindkey,
            "Bindkey (32 hex characters)",
            PluginConfigFieldType.Password,
            Required: true,
            Sensitive: true,
            DefaultValue: null,
            Description: "The device's 16-byte AES bindkey as 32 hexadecimal characters.");

        return new ConfigFlowResult.NextStep(
            ConfigFlowStep.Form(
                StepForm,
                "Enter the device and its bindkey",
                new[] { externalIdField, bindkeyField },
                description: "Provide the device MAC and its bindkey. The key is stored encrypted and never shown again."));
    }

    private async Task<ConfigFlowResult> HandleFormAsync(
        IReadOnlyDictionary<string, object?> answers,
        InstanceActionContext context,
        CancellationToken ct)
    {
        var externalIdRaw = answers.TryGetValue(FieldExternalId, out var eid) ? eid?.ToString()?.Trim() : null;
        if (string.IsNullOrWhiteSpace(externalIdRaw) || !MacRegex().IsMatch(externalIdRaw))
        {
            return new ConfigFlowResult.Retry("Enter a valid device MAC address (six colon-separated hex bytes, e.g. A4:C1:38:12:34:56).");
        }

        var bindkeyRaw = answers.TryGetValue(FieldBindkey, out var bk) ? bk?.ToString()?.Trim() : null;
        if (string.IsNullOrWhiteSpace(bindkeyRaw) || !BindkeyRegex().IsMatch(bindkeyRaw))
        {
            return new ConfigFlowResult.Retry("The bindkey must be exactly 32 hexadecimal characters (16 bytes).");
        }

        var externalId = externalIdRaw.ToUpperInvariant();
        var bindkeyHex = bindkeyRaw.ToLowerInvariant();

        BluetoothBindkeyDispatchResult dispatch;
        try
        {
            await _plugin.PersistBindkeyAsync(externalId, bindkeyHex, ct);
            dispatch = await _plugin.NotifyBindkeyUpdatedAsync(externalId, bindkeyHex, ct);

            await context.HostServices.AuditSink.WriteAsync(
                "BluetoothBindkeySet",
                "Device",
                actorUserId: context.UserId,
                metadata: new { externalId, dispatch = dispatch.Outcome.ToString() },
                cancellationToken: ct);
        }
        catch (Exception ex)
        {
            return new ConfigFlowResult.Error($"Saving the bindkey failed: {ex.Message}");
        }

        var friendly = _plugin.DiscoveredDevices.TryGetValue(externalId, out var dev) && BluetoothDisplayText.Plain(dev.FriendlyName) is { Length: > 0 } name
            ? name
            : externalId;
        if (dispatch.Outcome != BluetoothBindkeyDispatchOutcome.Delivered)
        {
            return new ConfigFlowResult.Error(
                $"The bindkey for {friendly} is saved, but {DescribeUndelivered(dispatch)} " +
                "It is sent when the device is next heard. If its readings still do not decode, run Set bindkey " +
                "again while the adapter is online and the device is advertising.");
        }

        return new ConfigFlowResult.Finish(new Dictionary<string, object?>
        {
            ["Success"] = true,
            ["ExternalId"] = externalId,
            ["Description"] = $"Bindkey saved for {friendly}. It was sent to the BLE adapter; encrypted readings decode from the next advertisement.",
        });
    }

    private static string DescribeUndelivered(BluetoothBindkeyDispatchResult dispatch) => dispatch.Outcome switch
    {
        BluetoothBindkeyDispatchOutcome.PartiallyDelivered =>
            $"{dispatch.Failed} of {dispatch.Matched} BLE adapter instance(s) did not receive it.",
        BluetoothBindkeyDispatchOutcome.NoAdapterOnline =>
            "no BLE adapter is online, so no adapter received it.",
        BluetoothBindkeyDispatchOutcome.AdapterKeyUnknown =>
            "this backend has not heard the device yet, so it could not seal the key to an adapter and no adapter received it.",
        BluetoothBindkeyDispatchOutcome.NoCommandChannel =>
            "this plugin can't reach the adapter (missing the workloads.command grant), so no adapter received it.",
        _ =>
            "sending it to the BLE adapter failed, so the adapter did not receive it.",
    };
}
