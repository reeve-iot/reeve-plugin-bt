using Reeve.Adapters.Bluetooth;
using Reeve.Adapters.Bluetooth.Discovery;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.Ble.Decoding;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddMetrics();

builder.Services.Configure<BluetoothAdapterOptions>(options =>
{
    builder.Configuration.GetSection("Bluetooth").Bind(options);

    var env = builder.Configuration;
    options.GatewayUrl = env[WorkloadSessionOptions.EnvVars.GatewayUrl] ?? options.GatewayUrl;
    options.WorkloadToken = env[WorkloadSessionOptions.EnvVars.WorkloadToken] ?? options.WorkloadToken;
    options.SpecHash = env[WorkloadSessionOptions.EnvVars.SpecHash] ?? options.SpecHash;
    options.InstanceId = env[WorkloadSessionOptions.EnvVars.InstanceId] ?? options.InstanceId;
    options.AppVersion = env[WorkloadSessionOptions.EnvVars.AppVersion] ?? options.AppVersion;
    options.ApiSchema = env[WorkloadSessionOptions.EnvVars.ApiSchema] ?? options.ApiSchema;
});

builder.Services.AddSingleton<IAdapterSecretEncryptor, AdapterSecretEncryptor>();
builder.Services.AddSingleton<BluetoothMetrics>();
builder.Services.AddSingleton<IBleDecodeMetrics>(sp => sp.GetRequiredService<BluetoothMetrics>());
builder.Services.AddSingleton<IBindkeyStore, FileBindkeyStore>();
builder.Services.AddSingleton<FileDeviceStore>();
builder.Services.AddSingleton<IBluetoothAdapterClient, BlueZAdapterClient>();
builder.Services.AddSingleton<BleAdvertisementParser>();

builder.Services.AddSingleton<IBleDecoder, MiBeaconDecoder>();
builder.Services.AddSingleton<IBleDecoder, BTHomeDecoder>();
builder.Services.AddSingleton<IBleDecoder, SwitchBotDecoder>();
builder.Services.AddSingleton<IBleDecoder, IbeaconDecoder>();

builder.Services.AddSingleton<BleDiscoveryHook>();

builder.Services.AddHostedService<BluetoothWorker>();

var host = builder.Build();

host.Run();
