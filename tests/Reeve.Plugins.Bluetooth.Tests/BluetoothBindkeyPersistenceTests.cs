using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.Bluetooth;

namespace Reeve.Plugins.Bluetooth.Tests;

public sealed class BluetoothBindkeyPersistenceTests
{
    private readonly BluetoothTestHostServices _host;
    private readonly BluetoothPlugin _plugin;
    private readonly Guid _instanceId = Guid.NewGuid();

    public BluetoothBindkeyPersistenceTests()
    {
        _host = new BluetoothTestHostServices();

        _plugin = new BluetoothPlugin(_instanceId, _host);
    }

    [Fact]
    public async Task PersistBindkeyAsync_WritesObjectWithSensitiveFlag()
    {
        const string deviceId = "AA:BB:CC:DD:EE:FF";
        const string bindkeyHex = "DEADBEEF01020304";

        await _plugin.PersistBindkeyAsync(deviceId, bindkeyHex, CancellationToken.None);

        var expectedKey = $"bindkey/{deviceId.Replace(':', '_')}";
        _host.ObjectStorageFake.Keys.Should().Contain(expectedKey,
            "bindkey must be stored under a pattern-valid bindkey/{{normalized-deviceId}}");

        _host.ObjectStorageFake.GetSensitiveFlag(expectedKey).Should().BeTrue(
            "bindkeys are crypto material; sensitive=true is required");
    }

    [Fact]
    public async Task PersistBindkeyAsync_MacAddress_ProducesPatternValidKey()
    {
        const string mac = "A4:C1:38:12:34:56";

        await _plugin.PersistBindkeyAsync(mac, "00112233445566778899aabbccddeeff", CancellationToken.None);

        var key = _host.ObjectStorageFake.Keys.Single();
        key.Should().Be("bindkey/A4_C1_38_12_34_56");
        key.Should().MatchRegex("^[A-Za-z0-9._/-]+$");
    }

    [Fact]
    public async Task PersistBindkeyAsync_StoresBindkeyHex()
    {
        const string deviceId = "11:22:33:44:55:66";
        const string bindkeyHex = "CAFEBABE";

        await _plugin.PersistBindkeyAsync(deviceId, bindkeyHex, CancellationToken.None);

        var bytes = await _host.ObjectStorageFake.GetBytesAsync($"bindkey/{deviceId.Replace(':', '_')}");
        var stored = Encoding.UTF8.GetString(bytes!);
        stored.Should().Be(bindkeyHex);
    }

    [Fact]
    public async Task DeletePersistedBindkeyAsync_RemovesObject()
    {
        const string deviceId = "77:88:99:AA:BB:CC";
        await _plugin.PersistBindkeyAsync(deviceId, "AABBCCDD", CancellationToken.None);

        await _plugin.DeletePersistedBindkeyAsync(deviceId, CancellationToken.None);

        _host.ObjectStorageFake.Keys.Should().NotContain($"bindkey/{deviceId.Replace(':', '_')}");
    }

    [Fact]
    public async Task PersistBindkeyAsync_DifferentDevices_GetDifferentKeys()
    {
        await _plugin.PersistBindkeyAsync("device-1", "AABBCCDD", CancellationToken.None);
        await _plugin.PersistBindkeyAsync("device-2", "11223344", CancellationToken.None);

        _host.ObjectStorageFake.Keys.Should().Contain("bindkey/device-1");
        _host.ObjectStorageFake.Keys.Should().Contain("bindkey/device-2");
    }
}

internal sealed class BluetoothTestHostServices : IPluginHostServices
{
    public FakeBluetoothObjectStorage ObjectStorageFake { get; } = new FakeBluetoothObjectStorage();
    private readonly Dictionary<Type, object> bag = new();

    public BluetoothTestHostServices()
    {
        bag[typeof(IObjectStorageAccess)] = new StorageAccess(ObjectStorageFake);
    }

    public Microsoft.Extensions.Logging.ILogger Logger { get; set; } = Substitute.For<ILogger>();
    public IPluginAuditSink AuditSink => NullBluetoothAuditSink.Instance;
    public IDeviceEventSink DeviceEvents { get; set; } = Substitute.For<IDeviceEventSink>();
    public Microsoft.Extensions.Caching.Memory.IMemoryCache Cache => throw new NotImplementedException();
    public IPluginDataProtector DataProtector { get; } = new IdentityProtector();
    public Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry IssueRegistry =>
        NullBluetoothIssueRegistry.Instance;
    public string ReplicaId { get; } = $"{Environment.MachineName}-{Guid.NewGuid():N}";

    public IReadOnlyCollection<string> GrantedPermissions { get; } = PluginPermissions.All.ToArray();
    public PluginDeviceTypeScope GrantedDeviceTypes { get; } = PluginDeviceTypeScope.AllTypes;

    public T? TryGet<T>() where T : class => bag.TryGetValue(typeof(T), out var v) ? (T)v : null;

    public BluetoothTestHostServices With<T>(T impl) where T : class
    {
        bag[typeof(T)] = impl;
        return this;
    }

    private sealed class IdentityProtector : IPluginDataProtector
    {
        public byte[] Protect(byte[] plaintext) => plaintext;
        public byte[] Unprotect(byte[] protectedData) => protectedData;
    }

    private sealed class StorageAccess(IObjectStorage objectStorage) : IObjectStorageAccess
    {
        public IObjectStorage Storage => objectStorage;
    }
}

internal sealed class NullBluetoothAuditSink : IPluginAuditSink
{
    public static readonly NullBluetoothAuditSink Instance = new();
    public Task WriteAsync(string action, string entityType, Guid? entityId = null,
        Guid? actorUserId = null, object? metadata = null, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}

internal sealed class NullBluetoothIssueRegistry : Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry
{
    public static readonly NullBluetoothIssueRegistry Instance = new();
    public Task RaiseIssueAsync(string code, Reeve.PluginAbstractions.Repairs.IssueSeverity severity, string message, string? fixHint = null, string? repairFlowId = null, IReadOnlyDictionary<string, object?>? metadata = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ClearIssueAsync(string code, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

internal sealed partial class FakeBluetoothObjectStorage : IObjectStorage
{
    private sealed record Entry(byte[] Data, bool Sensitive, DateTimeOffset CreatedUtc, DateTimeOffset UpdatedUtc);
    private readonly ConcurrentDictionary<string, Entry> _store = new(StringComparer.Ordinal);

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z0-9._/\\-]+$", System.Text.RegularExpressions.RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial System.Text.RegularExpressions.Regex KeyPatternRegex();

    private static readonly System.Text.RegularExpressions.Regex KeyPattern = KeyPatternRegex();

    private static void ValidateKey(string key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > 512 || !KeyPattern.IsMatch(key))
            throw new ArgumentException(
                $"Object key '{key}' does not match the required pattern {KeyPattern}.", nameof(key));
    }

    public bool? GetSensitiveFlag(string key)
        => _store.TryGetValue(key, out var e) ? e.Sensitive : null;
    public IReadOnlyCollection<string> Keys => _store.Keys.ToArray();
    private int _reads;
    public int Reads => Volatile.Read(ref _reads);

    public Task<bool> ExistsAsync(string key, CancellationToken ct = default)
    {
        ValidateKey(key);
        Interlocked.Increment(ref _reads);
        return Task.FromResult(_store.ContainsKey(key));
    }
    public Task<ObjectMetadata?> GetMetadataAsync(string key, CancellationToken ct = default)
    {
        if (!_store.TryGetValue(key, out var e)) return Task.FromResult<ObjectMetadata?>(null);
        return Task.FromResult<ObjectMetadata?>(new ObjectMetadata(key, e.Data.Length, e.CreatedUtc, e.UpdatedUtc));
    }
    public Task<byte[]?> GetBytesAsync(string key, CancellationToken ct = default)
    {
        ValidateKey(key);
        Interlocked.Increment(ref _reads);
        _store.TryGetValue(key, out var e);
        return Task.FromResult<byte[]?>(e?.Data);
    }
    public Task PutBytesAsync(string key, ReadOnlyMemory<byte> data, PutOptions? options = null, CancellationToken ct = default)
    {
        ValidateKey(key);
        var now = DateTimeOffset.UtcNow;
        var bytes = data.ToArray();
        _store.AddOrUpdate(key,
            _ => new Entry(bytes, options?.Sensitive ?? false, now, now),
            (_, old) => new Entry(bytes, options?.Sensitive ?? false, old.CreatedUtc, now));
        return Task.CompletedTask;
    }
    public Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default)
    {
        _store.TryGetValue(key, out var e);
        Stream? s = e is null ? null : new MemoryStream(e.Data, writable: false);
        return Task.FromResult(s);
    }
    public Task PutStreamAsync(string key, Stream source, long? sizeHint = null, PutOptions? options = null, CancellationToken ct = default)
    {
        using var ms = new MemoryStream(); source.CopyTo(ms);
        return PutBytesAsync(key, ms.ToArray(), options, ct);
    }
    public Task<bool> DeleteAsync(string key, CancellationToken ct = default)
    {
        ValidateKey(key);
        return Task.FromResult(_store.TryRemove(key, out _));
    }
    public async IAsyncEnumerable<string> ListKeysAsync(string? keyPrefix = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var k in _store.Keys)
            if (keyPrefix is null || k.StartsWith(keyPrefix, StringComparison.Ordinal))
                yield return k;
        await Task.CompletedTask;
    }
    public ObjectStorageLimits Limits => new(50 * 1024 * 1024);
}
