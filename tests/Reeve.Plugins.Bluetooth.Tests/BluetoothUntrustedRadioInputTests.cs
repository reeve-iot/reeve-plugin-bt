using System.Text.Json;
using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Xunit;

namespace Reeve.Plugins.Bluetooth.Tests;

// Any transmitter in radio range picks its own name and address, so what the adapter forwards from the air is
// untrusted input to the plugin, which runs inside the host process.
public sealed class BluetoothUntrustedRadioInputTests
{
    private const string Mac = "A4:C1:38:12:34:56";

    private readonly BluetoothTestHostServices _host = new();
    private readonly Guid _instanceId = Guid.NewGuid();
    private readonly BluetoothPlugin _plugin;

    public BluetoothUntrustedRadioInputTests()
    {
        _host.DeviceEvents = new RecordingDeviceEventSink();
        _plugin = new BluetoothPlugin(_instanceId, _host);
    }

    [Fact]
    public async Task BindkeysView_EscapesTheAdvertisedName()
    {
        await _plugin.IngestDiscoveredDeviceAsync(
            new DiscoveredDeviceMessage(Mac, "Unknown", FriendlyName: "![x](https://attacker.example/p.png)\n| forged | row |"));

        var content = await _plugin.BuildViewAsync("bindkeys", CancellationToken.None);

        var rows = content!.Payload.Split('\n').Where(l => l.StartsWith('|')).ToArray();
        rows.Should().HaveCount(3, "the header, the separator and the one device: a line break in a name forges no row");
        rows[2].Should().Contain(Mac);
        rows[2].Should().NotContain("![x](", "an advertised name must not render as an image or a link");
        rows[2].Should().Contain(@"\!\[x\]\(https://attacker.example/p.png\)");
        rows[2].Split(new[] { " | " }, StringSplitOptions.None).Should().HaveCount(3,
            "a '|' in a name is escaped and does not open a cell");
    }

    [Fact]
    public async Task SetBindkeyForm_ListsAnAdvertisedNameOnOneLine()
    {
        await _plugin.IngestDiscoveredDeviceAsync(
            new DiscoveredDeviceMessage(Mac, "Unknown", FriendlyName: "Sensor\n• Kitchen — 11:22:33:44:55:66\u202E"));

        var result = await _plugin.InstanceActionFlows.Single(f => f.ActionId == "set-bindkey")
            .SubmitAsync("set-bindkey-intro", new Dictionary<string, object?>(), Context(), CancellationToken.None);

        var description = result.Should().BeOfType<ConfigFlowResult.NextStep>()
            .Subject.Step.Fields!.Single(f => f.Name == "ExternalId").Description!;
        description.Split('\n').Count(l => l.StartsWith('•')).Should().Be(1);
        description.Should().NotContain("\u202E");
    }

    [Fact]
    public async Task HashedDiscoveryCandidates_AreNotHeld()
    {
        for (var i = 0; i < 100; i++)
        {
            await _plugin.IngestDiscoveredDeviceAsync(new DiscoveredDeviceMessage(
                $"candidate-hash-{i}", "Unknown", FriendlyName: "anything", Capabilities: ["ble-candidate"]));
        }

        _plugin.DiscoveredDevices.Should().BeEmpty("only a MAC address can be given a bindkey");
    }

    [Fact]
    public async Task DeviceRegistry_IsBounded_AndKeepsClassifiedSensors()
    {
        await _plugin.IngestDiscoveredDeviceAsync(SensorDiscovery(Mac));

        for (var i = 0; i < BluetoothPlugin.MaxTrackedDevices + 200; i++)
        {
            await _plugin.IngestDiscoveredDeviceAsync(new DiscoveredDeviceMessage(RandomStaticAddress(i), "Unknown"));
        }

        _plugin.DiscoveredDevices.Count.Should().BeLessThanOrEqualTo(BluetoothPlugin.MaxTrackedDevices);
        _plugin.DiscoveredDevices.Should().ContainKey(Mac, "a flood of unclassified devices does not evict a sensor");
        _plugin.DiscoveredDevices[Mac].Should().BeOfType<DiscoveredSensorDevice>();
    }

    [Fact]
    public async Task AdapterKeys_AreBounded()
    {
        var adapterKey = new AdapterSecretEncryptor().PublicKeyHex;
        for (var i = 0; i < BluetoothPlugin.MaxTrackedDevices + 200; i++)
        {
            await _plugin.IngestDeviceStateAsync(new DeviceStateMessage(RandomStaticAddress(i),
                new Dictionary<string, object> { [BluetoothPlugin.AdapterPublicKeyStateKey] = adapterKey },
                Timestamp: DateTimeOffset.UtcNow));
        }

        _plugin.TrackedAdapterKeyCount.Should().BeLessThanOrEqualTo(BluetoothPlugin.MaxTrackedDevices);
        _plugin.DiscoveredDevices.Count.Should().BeLessThanOrEqualTo(BluetoothPlugin.MaxTrackedDevices);
        _plugin.OnlineAdapterCount().Should().Be(1);
    }

    [Theory]
    [InlineData("Kitchen\r\nsensor", "Kitchen sensor")]
    [InlineData("\u202Egnp.exe", "gnp.exe")]
    [InlineData("  padded\tname  ", "padded name")]
    [InlineData(null, "")]
    public void Plain_DropsControlAndFormattingCharacters(string? input, string expected) =>
        BluetoothDisplayText.Plain(input).Should().Be(expected);

    [Fact]
    public void Plain_CapsTheLength() =>
        BluetoothDisplayText.Plain(new string('a', 500)).Length.Should().Be(BluetoothDisplayText.MaxLength);

    [Fact]
    public void MarkdownCode_CannotCloseTheCodeSpanOrTheCell() =>
        BluetoothDisplayText.MarkdownCode("AA`|<b>").Should().Be("`AA<b>`");

    private static string RandomStaticAddress(int i) =>
        $"C0:00:{(i >> 16) & 0xFF:X2}:{(i >> 8) & 0xFF:X2}:{i & 0xFF:X2}:01";

    private static DiscoveredDeviceMessage SensorDiscovery(string mac)
    {
        var payload = JsonSerializer.SerializeToElement(new { capabilities = new[] { "Temperature" } });
        return new DiscoveredDeviceMessage(mac, "Xiaomi", FriendlyName: "Thermometer", Capabilities: ["Temperature"],
            Metadata: new Dictionary<string, object> { [BluetoothPlugin.BleDiscoveryMetadataKey] = payload });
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
}
