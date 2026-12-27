using System.Runtime.Versioning;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Xunit;

namespace Reeve.Adapters.Bluetooth.Tests;

public sealed class FileDeviceStoreTests : IDisposable
{
    private readonly TemporaryDeviceStore _store = new();

    public void Dispose() => _store.Dispose();

    [Fact]
    public void Devices_SurviveARestart()
    {
        _store.Open().Save(new SnapshotPayload(
            [new DiscoveredDeviceMessage("C0:11:22:33:44:55", "iBeacon", FriendlyName: "Keys", Capabilities: ["IBeacon"],
                Metadata: new Dictionary<string, object> { ["__bleDiscovery"] = new Dictionary<string, object> { ["capabilities"] = new[] { "IBeacon" } } })],
            [new DeviceStateMessage("C0:11:22:33:44:55", new Dictionary<string, object> { ["presence"] = false })]));

        var loaded = _store.Open().Load();

        var device = loaded.Devices.Should().ContainSingle().Subject;
        device.FriendlyName.Should().Be("Keys");
        device.Capabilities.Should().Equal("IBeacon");
        ((JsonElement)device.Metadata!["__bleDiscovery"]).GetProperty("capabilities")[0].GetString().Should().Be("IBeacon");
        ((JsonElement)loaded.States.Should().ContainSingle().Subject.Telemetry["presence"]).GetBoolean().Should().BeFalse();
    }

    [Fact]
    public void WithoutAFile_ThereAreNoDevices() => _store.Open().Load().Devices.Should().BeEmpty();

    [Theory]
    [InlineData("{\"devices\":[")]
    [InlineData("{}")]
    [InlineData("null")]
    public void AnUnreadableFile_LoadsNoDevices_AndTheNextSaveReplacesIt(string contents)
    {
        File.WriteAllText(_store.FilePath, contents);

        var store = _store.Open();
        store.Load().Devices.Should().BeEmpty();

        store.Save(new SnapshotPayload([new DiscoveredDeviceMessage("C0:11:22:33:44:55", "iBeacon")], []));
        _store.Open().Load().Devices.Should().ContainSingle();
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void TheFile_IsReadableByItsOwnerOnly()
    {
        _store.Open().Save(new SnapshotPayload([], []));

        File.GetUnixFileMode(_store.FilePath).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
