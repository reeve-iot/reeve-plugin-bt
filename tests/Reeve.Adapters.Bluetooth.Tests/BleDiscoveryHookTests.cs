using AwesomeAssertions;
using Reeve.Adapters.Protocol.Session;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Adapters.Bluetooth.Discovery;
using Reeve.Adapters.Protocol;
using Reeve.Discovery.Contracts;
using Xunit;
using Reeve.Ble.Decoding;

namespace Reeve.Adapters.Bluetooth.Tests;

public class BleDiscoveryHookTests : IDisposable
{
    private readonly FakeBluetoothAdapterClient _adapterClient;
    private readonly ILogger<BleDiscoveryHook> _logger;
    private BleDiscoveryHook _hook;

    public BleDiscoveryHookTests()
    {
        _adapterClient = new FakeBluetoothAdapterClient();
        _logger = Substitute.For<ILogger<BleDiscoveryHook>>();
        _hook = new BleDiscoveryHook(_adapterClient, _logger);
    }

    public void Dispose() => _hook.Dispose();

    [Fact]
    public async Task Disposing_after_the_worker_stopped_it_does_not_throw()
    {
        // BluetoothWorker.StopAsync disposes the hook, then the DI container disposes the singleton on shutdown.
        _hook.Dispose();

        await FluentActions.Awaiting(() => _hook.DisposeAsync().AsTask()).Should().NotThrowAsync(
            "a throw here escapes the host's DisposeAsync and aborts the adapter on every stop");
    }

    [Fact]
    public async Task Disposing_twice_asynchronously_does_not_throw()
    {
        await _hook.DisposeAsync();

        await FluentActions.Awaiting(() => _hook.DisposeAsync().AsTask()).Should().NotThrowAsync();
        FluentActions.Invoking(_hook.Dispose).Should().NotThrow();
    }


    [Fact]
    public void ComputeIdentifierHash_IsReproducibleForSameMac()
    {
        var hash1 = BleDiscoveryHook.ComputeIdentifierHash("AA:BB:CC:DD:EE:FF");
        var hash2 = BleDiscoveryHook.ComputeIdentifierHash("AA:BB:CC:DD:EE:FF");

        hash1.Should().Be(hash2);
    }

    [Fact]
    public void ComputeIdentifierHash_IsCaseInsensitive()
    {
        var lower = BleDiscoveryHook.ComputeIdentifierHash("aa:bb:cc:dd:ee:ff");
        var upper = BleDiscoveryHook.ComputeIdentifierHash("AA:BB:CC:DD:EE:FF");

        lower.Should().Be(upper);
    }

    [Fact]
    public void ComputeIdentifierHash_IsDifferentForDifferentMacs()
    {
        var hash1 = BleDiscoveryHook.ComputeIdentifierHash("AA:BB:CC:DD:EE:FF");
        var hash2 = BleDiscoveryHook.ComputeIdentifierHash("11:22:33:44:55:66");

        hash1.Should().NotBe(hash2);
    }

    [Fact]
    public void ComputeIdentifierHash_IsUrlSafeBase64WithNoSpecialChars()
    {
        var macs = Enumerable.Range(0, 64)
            .Select(i => $"{i:X2}:{i + 1:X2}:{i + 2:X2}:{i + 3:X2}:{i + 4:X2}:{i + 5:X2}");

        foreach (var mac in macs)
        {
            var hash = BleDiscoveryHook.ComputeIdentifierHash(mac);
            hash.Should().NotContain("+", because: "hash must be URL-safe");
            hash.Should().NotContain("/", because: "hash must be URL-safe");
            hash.Should().NotContain("=", because: "hash must not be padded");
        }
    }


    [Fact]
    public async Task OnAdvertisement_WithPublishDelegate_PublishesDiscoveryKeyedOnTheHash()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var published = new List<DiscoveredDeviceMessage>();
        _hook.SetPublishDelegate(msg =>
        {
            published.Add(msg);
            return true;
        });

        var adv = MakeAdvertisement("AA:BB:CC:DD:EE:FF");

        _adapterClient.RaiseAdvertisement(adv);

        await _hook.FlushPendingAsync(cts.Token);

        published.Should().HaveCount(1);
        var expectedHash = BleDiscoveryHook.ComputeIdentifierHash("AA:BB:CC:DD:EE:FF");
        published[0].ExternalId.Should().Be(expectedHash);
        published[0].Capabilities.Should().Contain("ble-candidate");
    }

    [Fact]
    public async Task PrivateAddresses_PublishNoCandidate()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var published = new List<DiscoveredDeviceMessage>();
        _hook.SetPublishDelegate(msg => { published.Add(msg); return true; });

        for (var i = 0; i < 100; i++)
        {
            _adapterClient.RaiseAdvertisement(MakeAdvertisement($"5A:00:00:00:00:{i:X2}"), stableAddress: false);
        }
        _adapterClient.RaiseAdvertisement(MakeAdvertisement("A4:C1:38:00:00:01"));
        await _hook.FlushPendingAsync(cts.Token);

        published.Should().ContainSingle()
            .Which.ExternalId.Should().Be(BleDiscoveryHook.ComputeIdentifierHash("A4:C1:38:00:00:01"));
    }

    [Fact]
    public async Task PublishedCandidate_MarkerEndsWith_candidate_MatchingTheBackendSink()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        DiscoveredDeviceMessage? captured = null;
        _hook.SetPublishDelegate(msg => { captured = msg; return true; });

        _adapterClient.RaiseAdvertisement(MakeAdvertisement("AA:BB:CC:DD:EE:FF"));
        await _hook.FlushPendingAsync(cts.Token);

        captured.Should().NotBeNull();
        captured!.Capabilities.Should().ContainSingle();
        captured.Capabilities!.Single().Should().Be("ble-candidate");
        captured.Capabilities!.Should().Contain(c => c.EndsWith("-candidate", StringComparison.Ordinal),
            "the backend sink keys candidate-routing on a Capabilities entry ending '-candidate'");
    }

    [Fact]
    public async Task OnAdvertisement_PublishedDiscovery_CarriesBleMetadata()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        DiscoveredDeviceMessage? captured = null;
        _hook.SetPublishDelegate(msg =>
        {
            captured = msg;
            return true;
        });

        var adv = MakeAdvertisement("AA:BB:CC:DD:EE:FF", rssi: -72, name: "TestDevice");

        _adapterClient.RaiseAdvertisement(adv);
        await _hook.FlushPendingAsync(cts.Token);

        captured.Should().NotBeNull();
        captured!.FriendlyName.Should().Be("TestDevice");
        captured.Metadata.Should().NotBeNull();
        captured.Metadata!.Should().ContainKey(EnvelopeMetadataKeys.BleRssi);
        captured.Metadata.Should().ContainKey(EnvelopeMetadataKeys.BleName);
        captured.Metadata[EnvelopeMetadataKeys.BleAddress].Should().Be("redacted-see-debug-log");
        FluentActions.Invoking(() => SessionProtocol.CreateData(captured)).Should().NotThrow(
            "the discovery frame must serialise without the reflection fallback Native AOT lacks");
    }

    [Fact]
    public async Task OnAdvertisement_SameMacTwice_PublishesOnlyOnce()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var published = new List<DiscoveredDeviceMessage>();
        _hook.SetPublishDelegate(msg =>
        {
            published.Add(msg);
            return true;
        });

        var adv = MakeAdvertisement("AA:BB:CC:DD:EE:FF");

        _adapterClient.RaiseAdvertisement(adv);
        _adapterClient.RaiseAdvertisement(adv);
        await _hook.FlushPendingAsync(cts.Token);

        published.Should().HaveCount(1);
    }

    [Fact]
    public async Task OnAdvertisement_DifferentMacs_PublishesForEach()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var published = new List<DiscoveredDeviceMessage>();
        _hook.SetPublishDelegate(msg =>
        {
            published.Add(msg);
            return true;
        });

        var adv1 = MakeAdvertisement("AA:BB:CC:DD:EE:01");
        var adv2 = MakeAdvertisement("AA:BB:CC:DD:EE:02");

        _adapterClient.RaiseAdvertisement(adv1);
        _adapterClient.RaiseAdvertisement(adv2);

        await _hook.FlushPendingAsync(cts.Token);

        published.Should().HaveCount(2);
        var ids = published.Select(m => m.ExternalId).ToList();
        ids.Should().Contain(BleDiscoveryHook.ComputeIdentifierHash("AA:BB:CC:DD:EE:01"));
        ids.Should().Contain(BleDiscoveryHook.ComputeIdentifierHash("AA:BB:CC:DD:EE:02"));
    }

    [Fact]
    public async Task OnAdvertisement_WithoutPublishDelegate_DoesNotThrow()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var adv = MakeAdvertisement("AA:BB:CC:DD:EE:FF");

        var act = async () =>
        {
            _adapterClient.RaiseAdvertisement(adv);
            await _hook.FlushPendingAsync(cts.Token);
        };

        await act.Should().NotThrowAsync();
    }


    [Fact]
    public async Task Dispose_UnregistersEventHandler_NoFurtherPublishes()
    {
        var published = new List<DiscoveredDeviceMessage>();
        _hook.SetPublishDelegate(msg =>
        {
            published.Add(msg);
            return true;
        });

        _hook.Dispose();

        var adv = MakeAdvertisement("AA:BB:CC:DD:EE:FF");
        _adapterClient.RaiseAdvertisement(adv);
        await Task.Delay(150);

        published.Should().BeEmpty();
    }


    private static BluetoothAdvertisement MakeAdvertisement(
        string mac,
        short rssi = -60,
        string? name = null)
    {
        return new BluetoothAdvertisement(
            Address: mac,
            Name: name,
            Rssi: rssi,
            ManufacturerData: new Dictionary<ushort, byte[]> { [0x0499] = [0x05, 0x12] },
            ServiceData: new Dictionary<string, byte[]>(),
            Timestamp: DateTimeOffset.UtcNow
        );
    }

    private sealed class FakeBluetoothAdapterClient : IBluetoothAdapterClient
    {
        public event EventHandler<BleSighting>? AdvertisementReceived;
        public event EventHandler<string>? ScanLost { add { } remove { } }

        public void RaiseAdvertisement(BluetoothAdvertisement adv, bool stableAddress = true)
            => AdvertisementReceived?.Invoke(this, new BleSighting(adv, stableAddress));

        public Task StartDiscoveryAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopDiscoveryAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
