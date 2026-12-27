using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session.Client;
using AwesomeAssertions;
using Xunit;
using Reeve.Ble.Decoding;

namespace Reeve.Adapters.Bluetooth.Tests;

public sealed class BluetoothSessionTransportWiringTests : IDisposable
{
    private readonly TemporaryDeviceStore _devices = new();

    public void Dispose() => _devices.Dispose();

    [Fact]
    public void CompositionRoot_LiftsGatewayUrlEnvOverride_OntoOptions()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Bluetooth:AdapterName"] = "hci0",
                [WorkloadSessionOptions.EnvVars.GatewayUrl] = "wss://reeve-backend:8443/ws/workloads/abc",
                [WorkloadSessionOptions.EnvVars.WorkloadToken] = "rwt_ble_env",
                [WorkloadSessionOptions.EnvVars.SpecHash] = "sha256:env",
                [WorkloadSessionOptions.EnvVars.InstanceId] = "abc",
            })
            .Build();

        var options = BindLikeProgram(configuration);

        options.GatewayUrl.Should().Be("wss://reeve-backend:8443/ws/workloads/abc",
            "the real transport factory must be built from the env-overridden gateway URL, not the empty section value");
        options.WorkloadToken.Should().Be("rwt_ble_env");
        options.SpecHash.Should().Be("sha256:env");
        options.InstanceId.Should().Be("abc");
    }

    [Fact]
    public async Task RealFactoryPath_WithValidGatewayUrl_Starts_WithoutInjectedFactory()
    {
        var worker = CreateWorker(gatewayUrl: "ws://127.0.0.1:59999/ws/workloads/abc", transportFactory: null);

        await worker.StartAsync(CancellationToken.None);

        await Task.Delay(50);
        worker.ExecuteTask.Should().NotBeNull("StartAsync must have scheduled ExecuteAsync");
        worker.ExecuteTask!.IsFaulted.Should().BeFalse(
            "with a valid gateway URL the worker enters its connect loop");

        await worker.StopAsync(CancellationToken.None);
        worker.Dispose();
    }

    [Fact]
    public async Task RealFactoryPath_WithEmptyGatewayUrl_FailsAtStart()
    {
        var worker = CreateWorker(gatewayUrl: string.Empty, transportFactory: null);

        await worker.StartAsync(CancellationToken.None);

        worker.ExecuteTask.Should().NotBeNull("StartAsync must have scheduled ExecuteAsync");
        var act = async () => await worker.ExecuteTask!;
        (await act.Should().ThrowAsync<UriFormatException>(
            "an empty gateway URL stops the adapter at start"))
            .Which.Message.Should().Contain("empty");

        worker.Dispose();
    }

    private static BluetoothAdapterOptions BindLikeProgram(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.Configure<BluetoothAdapterOptions>(options =>
        {
            configuration.GetSection("Bluetooth").Bind(options);
            options.GatewayUrl = configuration[WorkloadSessionOptions.EnvVars.GatewayUrl] ?? options.GatewayUrl;
            options.WorkloadToken = configuration[WorkloadSessionOptions.EnvVars.WorkloadToken] ?? options.WorkloadToken;
            options.SpecHash = configuration[WorkloadSessionOptions.EnvVars.SpecHash] ?? options.SpecHash;
            options.InstanceId = configuration[WorkloadSessionOptions.EnvVars.InstanceId] ?? options.InstanceId;
            options.AppVersion = configuration[WorkloadSessionOptions.EnvVars.AppVersion] ?? options.AppVersion;
            options.ApiSchema = configuration[WorkloadSessionOptions.EnvVars.ApiSchema] ?? options.ApiSchema;
        });
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<BluetoothAdapterOptions>>().Value;
    }

    private BluetoothWorker CreateWorker(string gatewayUrl, IWorkloadClientTransportFactory? transportFactory)
    {
        var options = Options.Create(new BluetoothAdapterOptions
        {
            GatewayUrl = gatewayUrl,
            WorkloadToken = "rwt_bt",
            InstanceId = Guid.NewGuid().ToString(),
            SpecHash = "sha256:bt",
            AppVersion = "1.0.0",
            BleDiscoveryEnabled = false,
            HealthPublishInterval = TimeSpan.FromSeconds(30),
        });

        return new BluetoothWorker(
            NullLogger<BluetoothWorker>.Instance,
            options,
            new NoopAdapterClient(),
            new BleAdvertisementParser(Array.Empty<IBleDecoder>(), CreateMetrics()),
            new InMemoryBindkeyStore(),
            _devices.Open(),
            new AdapterSecretEncryptor(),
            transportFactory: transportFactory,
            bleDiscoveryHook: null);
    }

    private static BluetoothMetrics CreateMetrics()
    {
        var meterFactory = Substitute.For<IMeterFactory>();
        var meter = new Meter("Reeve.Adapters.Bluetooth.WiringTests");
        meterFactory.Create(Arg.Any<MeterOptions>()).Returns(meter);
        return new BluetoothMetrics(meterFactory);
    }

    private sealed class NoopAdapterClient : IBluetoothAdapterClient
    {
        public event EventHandler<BleSighting>? AdvertisementReceived { add { } remove { } }
        public event EventHandler<string>? ScanLost { add { } remove { } }
        public Task StartDiscoveryAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopDiscoveryAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
