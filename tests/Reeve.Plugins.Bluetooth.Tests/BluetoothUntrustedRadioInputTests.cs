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
        rows[2].Should().NotContain("https://", "a bare URL would be autolinked");
        rows[2].Should().Contain(@"\!\[x\]\(https\:\/\/attacker\.example\/p\.png\)");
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
    public async Task DeviceRegistry_IsBounded_AndKeepsASensorThatKeepsAdvertising()
    {
        var adapterKey = new AdapterSecretEncryptor().PublicKeyHex;
        await _plugin.IngestDiscoveredDeviceAsync(SensorDiscovery(Mac));

        for (var i = 0; i < 2 * BluetoothPlugin.MaxTrackedDevices; i++)
        {
            await _plugin.IngestDiscoveredDeviceAsync(new DiscoveredDeviceMessage(RandomStaticAddress(i), "Unknown"));
            if (i % 500 == 0)
                await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, adapterKey, ("temperature", 20.0)));
        }

        _plugin.DiscoveredDevices.Count.Should().BeLessThanOrEqualTo(BluetoothPlugin.MaxTrackedDevices);
        _plugin.DiscoveredDevices.Should().ContainKey(Mac, "a flood of unclassified devices does not evict a sensor still heard");
        _plugin.DiscoveredDevices[Mac].Should().BeOfType<DiscoveredSensorDevice>();
    }

    [Fact]
    public async Task ConcurrentFrames_KeepTheBounds()
    {
        var adapterKey = new AdapterSecretEncryptor().PublicKeyHex;
        await Parallel.ForAsync(0, 12_000, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (i, ct) =>
        {
            var mac = RandomStaticAddress(i);
            await _plugin.IngestDiscoveredDeviceAsync(new DiscoveredDeviceMessage(mac, "Unknown"), ct);
            await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(mac, adapterKey), ct);
        });

        _plugin.DiscoveredDevices.Count.Should().BeLessThanOrEqualTo(BluetoothPlugin.MaxTrackedDevices + 8);
        _plugin.TrackedAdapterKeyCount.Should().BeLessThanOrEqualTo(BluetoothPlugin.MaxTrackedDevices + 8);
    }

    [Fact]
    public async Task ASensorEvictedByAFlood_KeepsItsNameWhenItReturns()
    {
        var sink = (RecordingDeviceEventSink)_host.DeviceEvents;
        var adapterKey = new AdapterSecretEncryptor().PublicKeyHex;
        await _plugin.IngestDiscoveredDeviceAsync(SensorDiscovery(Mac));
        for (var i = 0; i < BluetoothPlugin.MaxTrackedDevices + 10; i++)
            await _plugin.IngestDiscoveredDeviceAsync(new DiscoveredDeviceMessage(RandomStaticAddress(i), "Unknown"));
        _plugin.DiscoveredDevices.Should().NotContainKey(Mac);

        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, adapterKey, ("temperature", 20.0)));

        _plugin.DiscoveredDevices[Mac].FriendlyName.Should().Be("Thermometer");
        sink.Discovered.Where(d => d.SourceId == Mac).Should().OnlyContain(d => d.FriendlyName == "Thermometer");
    }

    [Fact]
    public async Task AnUnclassifiedDeviceEvictedByAFlood_DoesNotKeepItsNameWhenItReturnsAsASensor()
    {
        var adapterKey = new AdapterSecretEncryptor().PublicKeyHex;
        await _plugin.IngestDiscoveredDeviceAsync(new DiscoveredDeviceMessage(Mac, "Unknown", FriendlyName: "Kitchen"));
        for (var i = 0; i < BluetoothPlugin.MaxTrackedDevices + 10; i++)
            await _plugin.IngestDiscoveredDeviceAsync(new DiscoveredDeviceMessage(RandomStaticAddress(i), "Unknown"));
        _plugin.DiscoveredDevices.Should().NotContainKey(Mac);

        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, adapterKey, ("temperature", 20.0)));

        _plugin.DiscoveredDevices[Mac].FriendlyName.Should().Be(Mac);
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

    [Fact]
    public async Task BindkeysView_DoesNotAutolinkAnAddress()
    {
        await _plugin.IngestDiscoveredDeviceAsync(
            new DiscoveredDeviceMessage(Mac, "Unknown", FriendlyName: "www.attacker.example mail@attacker.example"));

        var content = await _plugin.BuildViewAsync("bindkeys", CancellationToken.None);

        content!.Payload.Should().NotContain("www.attacker").And.NotContain("mail@attacker");
    }

    [Fact]
    public async Task BindkeysView_ShowsANameMadeOnlyOfInvisibleCharactersAsUnnamed()
    {
        await _plugin.IngestDiscoveredDeviceAsync(new DiscoveredDeviceMessage(Mac, "Unknown", FriendlyName: "\u202E\u200B"));

        var content = await _plugin.BuildViewAsync("bindkeys", CancellationToken.None);

        content!.Payload.Should().Contain("_unnamed_");
    }

    [Fact]
    public async Task ForgedSensorFlood_DoesNotEvictASensorThatKeepsAdvertising()
    {
        var adapterKey = new AdapterSecretEncryptor().PublicKeyHex;
        await _plugin.IngestDiscoveredDeviceAsync(SensorDiscovery(Mac));

        for (var i = 0; i < 2 * BluetoothPlugin.MaxTrackedDevices; i++)
        {
            await _plugin.IngestDiscoveredDeviceAsync(SensorDiscovery(RandomStaticAddress(i)));
            if (i % 500 == 0)
                await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, adapterKey, ("temperature", 20.0)));
        }

        _plugin.DiscoveredDevices.Count.Should().BeLessThanOrEqualTo(BluetoothPlugin.MaxTrackedDevices);
        _plugin.DiscoveredDevices.Should().ContainKey(Mac, "the device heard least recently is evicted, not the one still advertising");
        _plugin.TrackedRegistryHeardCount.Should().BeLessThanOrEqualTo(2 * BluetoothPlugin.MaxTrackedDevices);

        var newcomer = "D0:00:00:00:00:01";
        await _plugin.IngestDiscoveredDeviceAsync(SensorDiscovery(newcomer));
        _plugin.DiscoveredDevices.Should().ContainKey(newcomer, "a full registry does not lock out a new sensor");
    }

    [Fact]
    public async Task BindkeySyncMarkers_AreBounded()
    {
        var sender = new FakeWorkloadCommandSender();
        _host.With<IWorkloadCommandSender>(sender);
        await _plugin.StartAsync(CancellationToken.None);
        var adapterKey = new AdapterSecretEncryptor().PublicKeyHex;

        for (var i = 0; i < BluetoothPlugin.MaxTrackedDevices + 500; i++)
            await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(RandomStaticAddress(i), adapterKey));

        _plugin.TrackedBindkeySyncCount.Should().BeLessThanOrEqualTo(BluetoothPlugin.MaxTrackedDevices);
        sender.Sent.Should().BeEmpty("no bindkey is stored for any of these devices");
    }

    [Fact]
    public async Task ABindkeySetAfterTheDeviceWasEvicted_IsDeliveredWhenTheDeviceIsNextHeard()
    {
        var sender = new FakeWorkloadCommandSender();
        _host.With<IWorkloadCommandSender>(sender);
        await _plugin.StartAsync(CancellationToken.None);
        var adapter = new AdapterSecretEncryptor();

        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, adapter.PublicKeyHex, ("temperature", 20.0)));
        for (var i = 0; i < BluetoothPlugin.MaxTrackedDevices + 10; i++)
            await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(RandomStaticAddress(i), adapter.PublicKeyHex));

        const string bindkey = "00112233445566778899aabbccddeeff";
        await _plugin.PersistBindkeyAsync(Mac, bindkey, CancellationToken.None);
        (await _plugin.NotifyBindkeyUpdatedAsync(Mac, bindkey, CancellationToken.None)).Outcome
            .Should().Be(BluetoothBindkeyDispatchOutcome.AdapterKeyUnknown, "the flood evicted the device's adapter key");

        await _plugin.IngestDeviceStateAsync(BleState.WithAdapterKey(Mac, adapter.PublicKeyHex, ("temperature", 20.1)));

        var (found, ciphertext) = sender.LastConfigureCiphertext(Mac);
        found.Should().BeTrue("the action promised the key is sent when the device is next heard");
        adapter.Decrypt(ciphertext!).Should().Be(bindkey);
    }

    [Fact]
    public async Task RestoringAnUnboundedCheckpoint_KeepsTheBounds()
    {
        var adapterKey = new AdapterSecretEncryptor().PublicKeyHex;
        var devices = new Dictionary<string, object>();
        var adapters = new Dictionary<string, object>();
        for (var i = 0; i < BluetoothPlugin.MaxTrackedDevices + 300; i++)
        {
            var mac = RandomStaticAddress(i);
            devices[mac] = new { deviceKind = "unknown", sourceId = mac, friendlyName = mac };
            devices[$"hash-{i}"] = new { deviceKind = "unknown", sourceId = $"hash-{i}", friendlyName = "x" };
            adapters[mac] = new { publicKeyHex = adapterKey, lastSeenUtc = DateTimeOffset.UtcNow.AddSeconds(-i) };
        }

        var json = JsonSerializer.Serialize(new { schemaVersion = 1, adapters, devices });
        await _plugin.RestoreCheckpointAsync(new WorkloadInstanceRef(Guid.NewGuid(), "ble-adapter"), json, CancellationToken.None);

        _plugin.DiscoveredDevices.Count.Should().BeLessThanOrEqualTo(BluetoothPlugin.MaxTrackedDevices);
        _plugin.DiscoveredDevices.Keys.Should().OnlyContain(k => BluetoothPlugin.IsBleAddress(k));
        _plugin.TrackedAdapterKeyCount.Should().Be(BluetoothPlugin.MaxTrackedDevices);
        _plugin.OnlineAdapterCount().Should().Be(1);
    }

    [Fact]
    public void IsBleAddress_RejectsATrailingLineBreak() =>
        BluetoothPlugin.IsBleAddress("AA:BB:CC:DD:EE:FF\n").Should().BeFalse();

    [Fact]
    public void Plain_CapsCombiningMarksAndDropsTagCharacters()
    {
        BluetoothDisplayText.Plain("a" + new string('\u0301', 5000)).Length.Should().BeLessThanOrEqualTo(BluetoothDisplayText.MaxLength);
        BluetoothDisplayText.Plain("ok\U000E0041\U000E0042").Should().Be("ok");
    }

    [Theory]
    [InlineData("Kitchen\r\nsensor", "Kitchen sensor")]
    [InlineData("\u202Egnp.exe", "gnp.exe")]
    [InlineData("  padded\tname  ", "padded name")]
    [InlineData(null, "")]
    public void Plain_DropsControlAndFormattingCharacters(string? input, string expected) =>
        BluetoothDisplayText.Plain(input).Should().Be(expected);

    [Theory]
    [InlineData("a\u2028b", "a b")]
    [InlineData("a\u2029b", "a b")]
    [InlineData("a\u00A0b", "a b")]
    [InlineData("a\u0007b", "ab")]
    [InlineData("a\uE000b", "ab")]
    [InlineData("a\u0378b", "ab")]
    [InlineData("a \u200B b", "a b")]
    [InlineData("   ", "")]
    [InlineData("\u202E\u200B", "")]
    public void Plain_TreatsSeparatorsAsOneSpaceAndDropsInvisibleCodePoints(string input, string expected) =>
        BluetoothDisplayText.Plain(input).Should().Be(expected);

    [Theory]
    [InlineData("ab cd", 2, "ab")]
    [InlineData("ab cd", 3, "ab ")]
    [InlineData("ab cd", 4, "ab c")]
    [InlineData("a b", 2, "a ")]
    [InlineData("abc", 0, "")]
    [InlineData("\U0001F600\U0001F600\U0001F600", 2, "\U0001F600\U0001F600")]
    public void Plain_CountsCodePointsAndTheSeparatorAgainstTheCap(string input, int maxLength, string expected) =>
        BluetoothDisplayText.Plain(input, maxLength).Should().Be(expected);

    [Fact]
    public void Markdown_EscapesAsciiPunctuationAndSymbolsOnly() =>
        BluetoothDisplayText.Markdown("a.b+c é€").Should().Be(@"a\.b\+c é€");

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
