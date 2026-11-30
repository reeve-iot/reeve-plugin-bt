using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Adapters.Bluetooth;
using AwesomeAssertions;
using Xunit;

namespace Reeve.Adapters.Bluetooth.Tests;

public sealed class BluetoothAdapterOptionsBindingTests
{
    [Fact]
    public void Binds_GatewaySessionCoordinates_From_Bluetooth_Section()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Bluetooth:GatewayUrl"] = "wss://reeve-backend:8443/ws/workloads/abc",
                ["Bluetooth:WorkloadToken"] = "rwt_ble_123",
                ["Bluetooth:SpecHash"] = "sha256:deadbeef",
                ["Bluetooth:InstanceId"] = "abc",
                ["Bluetooth:AppVersion"] = "1.2.3",
            })
            .Build();

        var options = Bind(configuration);

        options.GatewayUrl.Should().Be("wss://reeve-backend:8443/ws/workloads/abc");
        options.WorkloadToken.Should().Be("rwt_ble_123");
        options.SpecHash.Should().Be("sha256:deadbeef");
        options.InstanceId.Should().Be("abc");
        options.AppVersion.Should().Be("1.2.3");
    }

    [Fact]
    public void GatewayCoordinates_Default_To_Empty_When_Unset()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Bluetooth:AdapterName"] = "hci0",
            })
            .Build();

        var options = Bind(configuration);

        options.GatewayUrl.Should().BeEmpty();
        options.WorkloadToken.Should().BeEmpty();
    }

    private static BluetoothAdapterOptions Bind(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.Configure<BluetoothAdapterOptions>(configuration.GetSection("Bluetooth"));
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<BluetoothAdapterOptions>>().Value;
    }
}
