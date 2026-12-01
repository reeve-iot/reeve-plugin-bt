using System.Runtime.Versioning;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Adapters.Bluetooth.Discovery;
using Xunit;

namespace Reeve.Adapters.Bluetooth.Tests;

public sealed class FileBindkeyStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "reeve-bt-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }

    private FileBindkeyStore NewStore() =>
        new(Options.Create(new BluetoothAdapterOptions { BindkeyStorePath = Path.Combine(_dir, "bindkeys.dat") }));

    [Fact]
    public void Bindkeys_SurviveARestart()
    {
        var key = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        NewStore().SetBindkey("A4:C1:38:12:34:56", key);

        NewStore().GetBindkey("a4:c1:38:12:34:56").Should().Equal(key);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void TheMasterKeyAndTheStore_AreReadableByTheirOwnerOnly()
    {
        NewStore().SetBindkey("A4:C1:38:12:34:56", new byte[16]);

        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.GetUnixFileMode(Path.Combine(_dir, "bindkeys.dat.key")).Should().Be(ownerOnly);
        File.GetUnixFileMode(Path.Combine(_dir, "bindkeys.dat")).Should().Be(ownerOnly);
        File.Exists(Path.Combine(_dir, "bindkeys.dat.tmp")).Should().BeFalse();
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void AStoreWrittenWithTheUmask_IsNarrowedToItsOwnerOnStart()
    {
        NewStore().SetBindkey("A4:C1:38:12:34:56", new byte[16]);
        var store = Path.Combine(_dir, "bindkeys.dat");
        var key = store + ".key";
        File.SetUnixFileMode(store, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        File.SetUnixFileMode(key, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        NewStore().GetBindkey("A4:C1:38:12:34:56").Should().NotBeNull();

        File.GetUnixFileMode(store).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.GetUnixFileMode(key).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public void ACorruptStore_LoadsEmpty()
    {
        NewStore().SetBindkey("A4:C1:38:12:34:56", new byte[16]);
        File.WriteAllText(Path.Combine(_dir, "bindkeys.dat"), "{ not json");

        NewStore().GetBindkey("A4:C1:38:12:34:56").Should().BeNull();
    }

    // The adapter runs as an unprivileged user. A store it cannot read must not load empty, because the next save
    // would replace every key in it.
    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void AStoreTheAdapterCannotRead_FailsTheStart()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "root reads the file whatever its mode");
        NewStore().SetBindkey("A4:C1:38:12:34:56", new byte[16]);
        var store = Path.Combine(_dir, "bindkeys.dat");
        File.SetUnixFileMode(store, UnixFileMode.None);

        var start = () => NewStore();

        start.Should().Throw<UnauthorizedAccessException>();
        File.GetUnixFileMode(store).Should().Be(UnixFileMode.None);
    }

    [Fact]
    public void AdvertisedNames_CannotForgeLogLines() =>
        BleDiscoveryHook.ForLog("Sensor\r\n[ERR] forged\u2028line\u202E").Should().Be("Sensor??[ERR] forged?line?");
}
