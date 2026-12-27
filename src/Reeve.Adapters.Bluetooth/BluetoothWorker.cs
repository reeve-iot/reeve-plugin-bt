using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using Reeve.Adapters.Bluetooth.Discovery;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.Ble.Decoding;

namespace Reeve.Adapters.Bluetooth;

public class BluetoothWorker : BackgroundService, IWorkloadSessionOwner, IWorkloadSessionObserver
{
    private static readonly ActivitySource ActivitySource = new("Reeve.Adapters.Bluetooth");
    private readonly ILogger<BluetoothWorker> _logger;
    private readonly BluetoothAdapterOptions _options;
    private readonly IBluetoothAdapterClient _adapterClient;
    private readonly BleAdvertisementParser _parser;
    private readonly IBindkeyStore _bindkeyStore;
    private readonly FileDeviceStore _deviceStore;
    private readonly IAdapterSecretEncryptor _encryptor;
    private readonly string _instanceId;
    private readonly BleDiscoveryHook? _bleDiscoveryHook;
    private readonly IWorkloadClientTransportFactory? _transportFactory;

    private readonly BleDeviceTable _devices;
    private readonly Channel<BleSighting> _advertisementChannel =
        Channel.CreateBounded<BleSighting>(new BoundedChannelOptions(512)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });

    private readonly TimeProvider _timeProvider;
    private WorkloadSessionClient? _client;
    private volatile string? _scanFault = DiscoveryStartingReason;
    private bool _full;
    private bool _saveFailed;

    internal const string DiscoveryStartingReason = "BLE discovery is starting";
    private TaskCompletionSource<string>? _scanLost;

    private static readonly TimeSpan ScanRetryInitialDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ScanRetryMaxDelay = TimeSpan.FromSeconds(30);

    public BluetoothWorker(
        ILogger<BluetoothWorker> logger,
        IOptions<BluetoothAdapterOptions> options,
        IBluetoothAdapterClient adapterClient,
        BleAdvertisementParser parser,
        IBindkeyStore bindkeyStore,
        FileDeviceStore deviceStore,
        IAdapterSecretEncryptor encryptor,
        IWorkloadClientTransportFactory? transportFactory = null,
        BleDiscoveryHook? bleDiscoveryHook = null,
        TimeProvider? timeProvider = null)
    {
        _logger = logger;
        _options = options.Value;
        _adapterClient = adapterClient;
        _parser = parser;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _devices = new BleDeviceTable(timeProvider, TimeSpan.FromHours(_options.ForgetAfterHours), _options.MaxTrackedDevices);
        _devices.Restore(deviceStore.Load());
        _bindkeyStore = bindkeyStore;
        _deviceStore = deviceStore;
        _encryptor = encryptor;
        _bleDiscoveryHook = _options.BleDiscoveryEnabled ? bleDiscoveryHook : null;
        _transportFactory = transportFactory;

        _instanceId = _options.InstanceId ?? Environment.MachineName.ToLowerInvariant();

        _adapterClient.AdvertisementReceived += OnAdvertisementReceived;
        _adapterClient.ScanLost += OnScanLost;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var sessionOptions = BuildSessionOptions();
        var transportFactory = _transportFactory ?? new ClientWebSocketTransportFactory(sessionOptions.GatewayUrl, ReadWorkloadToken);
        await using var client = new WorkloadSessionClient(sessionOptions, transportFactory, this, this);
        _client = client;

        _bleDiscoveryHook?.SetPublishDelegate(discovery => client.PublishAsync(discovery, stoppingToken));

        var session = client.RunAsync(stoppingToken);
        var scanner = KeepScanningAsync(client, stoppingToken);
        var processor = ProcessAdvertisementsAsync(client, stoppingToken);
        var publisher = PublishPeriodicallyAsync(client, stoppingToken);

        try
        {
            await Task.WhenAll(session, scanner, processor, publisher);
        }
        finally
        {
            _client = null;
        }
    }

    internal static TimeSpan ScanRetryDelay(int failures)
    {
        var doubled = ScanRetryInitialDelay * Math.Pow(2, Math.Clamp(failures - 1, 0, 16));
        return doubled < ScanRetryMaxDelay ? doubled : ScanRetryMaxDelay;
    }

    private async Task KeepScanningAsync(WorkloadSessionClient client, CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            var lost = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _scanLost, lost);
            try
            {
                await _adapterClient.StartDiscoveryAsync(ct);
                failures = 0;
                ReportScan(client, null, ct);

                var reason = await lost.Task.WaitAsync(ct);
                _logger.LogWarning("BLE scanning stopped ({Reason}); re-arming discovery.", reason);
                ReportScan(client, reason, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                failures++;
                _logger.LogError(ex, "Failed to start BLE discovery (attempt {Attempt}); retrying with backoff.", failures);
                ReportScan(client, $"BLE discovery could not start: {ex.Message}", ct);
            }

            try
            {
                await Task.Delay(ScanRetryDelay(failures), _timeProvider, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void OnScanLost(object? sender, string reason) => Volatile.Read(ref _scanLost)?.TrySetResult(reason);

    private void ReportScan(WorkloadSessionClient client, string? fault, CancellationToken ct)
    {
        _scanFault = fault;
        client.PublishAsync(CurrentHealth(), ct);
        PublishRadioHealth(client);
    }

    private void PublishRadioHealth(WorkloadSessionClient client) =>
        _ = client.PublishAsync(CurrentRadioHealth(), BluetoothRadioHealth.DataKind, AdapterJsonContext.Default.BluetoothRadioHealth);

    private BluetoothRadioHealth CurrentRadioHealth()
    {
        var timestamp = _timeProvider.GetUtcNow();
        return _scanFault is { } fault
            ? new BluetoothRadioHealth(_instanceId, BluetoothRadioHealth.Degraded, fault, timestamp)
            : new BluetoothRadioHealth(_instanceId, BluetoothRadioHealth.Online, null, timestamp);
    }

    private AdapterHealthMessage CurrentHealth() => _scanFault is { } fault
        ? BuildHealth(AdapterStatus.Degraded, fault)
        : BuildHealth(AdapterStatus.Online);

    private string ReadWorkloadToken()
    {
        var live = Environment.GetEnvironmentVariable(WorkloadSessionOptions.EnvVars.WorkloadToken);
        return string.IsNullOrWhiteSpace(live) ? _options.WorkloadToken : live;
    }

    private WorkloadSessionOptions BuildSessionOptions() => new()
    {
        GatewayUrl = new Uri(_options.GatewayUrl),
        WorkloadToken = _options.WorkloadToken,
        InstanceId = _instanceId,
        AppVersion = _options.AppVersion,
        SpecHash = _options.SpecHash,
        ApiSchema = _options.ApiSchema,
        Protocol = new ProtocolRange(ProtocolConstants.Version, ProtocolConstants.Version)
    };

    public ValueTask<SnapshotPayload> BuildSnapshotAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(_devices.Snapshot());

    public ValueTask<AdapterCommandResponse> HandleCommandAsync(AdapterCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return ValueTask.FromResult(command.CommandKind switch
            {
                "configure" => HandleConfigure(command),
                _ => new AdapterCommandResponse(command.CorrelationId, false, ErrorCode: "unsupported_command",
                        ErrorMessage: $"Unknown command kind '{command.CommandKind}'")
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling command {Kind}", command.CommandKind);
            return ValueTask.FromResult(new AdapterCommandResponse(command.CorrelationId, false, ErrorCode: "handler_error", ErrorMessage: ex.Message));
        }
    }

    private AdapterCommandResponse HandleConfigure(AdapterCommand command)
    {
        var payload = JsonSerializer.Deserialize(command.PayloadJson ?? "{}", AdapterJsonContext.Default.JsonElement);
        if (!payload.TryGetProperty("externalId", out var externalIdEl) ||
            !payload.TryGetProperty("bindkeyCiphertext", out var bindkeyEl))
        {
            return new AdapterCommandResponse(command.CorrelationId, false, ErrorCode: "invalid_payload",
                ErrorMessage: "configure requires externalId + bindkeyCiphertext");
        }

        var externalId = externalIdEl.GetString();
        if (externalId == null)
        {
            return new AdapterCommandResponse(command.CorrelationId, false, ErrorCode: "invalid_payload",
                ErrorMessage: "configure requires a non-null externalId");
        }

        if (bindkeyEl.ValueKind == JsonValueKind.Null)
        {
            _bindkeyStore.RemoveBindkey(externalId);
            _devices.ForgetReadings(externalId);
            _logger.LogInformation("Removed bindkey for device");
            return new AdapterCommandResponse(command.CorrelationId, true);
        }

        if (bindkeyEl.ValueKind != JsonValueKind.String)
        {
            return new AdapterCommandResponse(command.CorrelationId, false, ErrorCode: "invalid_payload",
                ErrorMessage: "configure requires bindkeyCiphertext to be a string, or null to remove the key");
        }

        var bindkeyHex = _encryptor.Decrypt(bindkeyEl.GetString()!);
        var bindkeyBytes = Convert.FromHexString(bindkeyHex);
        _bindkeyStore.SetBindkey(externalId, bindkeyBytes);
        CryptographicOperations.ZeroMemory(bindkeyBytes);
        _logger.LogInformation("Configured bindkey for device");

        return new AdapterCommandResponse(command.CorrelationId, true);
    }

    private void OnAdvertisementReceived(object? sender, BleSighting sighting)
    {
        _advertisementChannel.Writer.TryWrite(sighting);
    }

    private async Task ProcessAdvertisementsAsync(WorkloadSessionClient client, CancellationToken ct)
    {
        try
        {
            await foreach (var sighting in _advertisementChannel.Reader.ReadAllAsync(ct))
            {
                var adv = sighting.Advertisement;
                using var activity = ActivitySource.StartActivity("ble.adapter.parse");
                try
                {
                    var data = _parser.Parse(adv);
                    if (data == null) continue;

                    if (_devices.Hear(adv.Address, data, BleDeviceTable.Admits(sighting, data)) is not { } heard)
                    {
                        continue;
                    }

                    if (heard.Announce)
                    {
                        var announced = _devices.KeepSensorIdentity(adv.Address, data);
                        PublishDiscovery(client, adv, announced with { Capabilities = heard.Merged.Capabilities.ToArray() }, ct);
                    }

                    if (heard.Publish)
                    {
                        PublishState(client, adv, heard.Merged, heard.SequenceNumber, ct);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Error processing advertisement");
                    activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void PublishDiscovery(WorkloadSessionClient client, BluetoothAdvertisement adv, DeviceData data, CancellationToken ct)
    {
        var discovery = new DiscoveredDeviceMessage(
            adv.Address,
            data.Vendor ?? "Unknown",
            ProductId: data.ProductId,
            FriendlyName: data.FriendlyName,
            Capabilities: data.Capabilities,
            Metadata: BuildDiscoveryMetadata(adv, data)
        );

        _devices.Remember(adv.Address, discovery);
        client.PublishAsync(discovery, ct);

        if (_options.RawAdvertisementLogging)
        {
            _logger.LogInformation("Discovered device: {Vendor} {ProductId}", data.Vendor, data.ProductId);
        }
    }

    private static IDictionary<string, object> BuildDiscoveryMetadata(BluetoothAdvertisement adv, DeviceData data)
    {
        var payload = new Dictionary<string, object?>
        {
            ["vendor"] = data.Vendor,
            ["productId"] = data.ProductId,
            ["friendlyName"] = data.FriendlyName,
            ["capabilities"] = data.Capabilities,
            ["telemetryKeys"] = data.Telemetry.Keys.ToArray(),
            ["name"] = adv.Name,
            ["serviceUuids"] = adv.ServiceData.Keys.ToArray(),
            ["manufacturerIds"] = adv.ManufacturerData.Keys.Select(k => (int)k).ToArray(),
            ["rssi"] = (int)adv.Rssi,
        };

        return new Dictionary<string, object> { [BleDiscoveryMetadataKey] = payload };
    }

    public const string BleDiscoveryMetadataKey = "__bleDiscovery";

    private void PublishState(WorkloadSessionClient client, BluetoothAdvertisement adv, MergedState merged, long counter, CancellationToken ct)
    {
        var state = new DeviceStateMessage(
            adv.Address,
            WithAdapterPublicKey(new Dictionary<string, object>(merged.Telemetry)),
            SignalQuality: adv.Rssi,
            Timestamp: adv.Timestamp,
            SequenceNumber: counter
        );

        _devices.Record(adv.Address, state);
        client.PublishAsync(state, ct);
    }

    private IDictionary<string, object> WithAdapterPublicKey(IDictionary<string, object> telemetry)
    {
        telemetry[AdapterPublicKeyTelemetryKey] = _encryptor.PublicKeyHex;
        return telemetry;
    }

    public const string AdapterPublicKeyTelemetryKey = "__adapterPubKey";

    private static readonly TimeSpan OfflineSweepInterval = TimeSpan.FromSeconds(15);

    private async Task PublishPeriodicallyAsync(WorkloadSessionClient client, CancellationToken stoppingToken)
    {
        var nextHealthUtc = DateTimeOffset.UtcNow;
        long? lastSweep = null;
        var tick = _options.HealthPublishInterval < OfflineSweepInterval ? _options.HealthPublishInterval : OfflineSweepInterval;
        if (tick < TimeSpan.FromMilliseconds(25))
        {
            tick = TimeSpan.FromMilliseconds(25);
        }

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var now = DateTimeOffset.UtcNow;
                if (now >= nextHealthUtc)
                {
                    client.PublishAsync(CurrentHealth(), stoppingToken);
                    PublishRadioHealth(client);
                    nextHealthUtc = now + _options.HealthPublishInterval;
                }

                if (lastSweep is not { } swept || _timeProvider.GetElapsedTime(swept) >= OfflineSweepInterval)
                {
                    lastSweep = _timeProvider.GetTimestamp();
                    SweepOfflineDevices(client, stoppingToken);
                    WarnWhenFull();
                    SaveDevices();
                }

                await Task.Delay(tick, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private AdapterHealthMessage BuildHealth(AdapterStatus status, string? error = null) => new(
        "bluetooth",
        _instanceId,
        status,
        ProtocolConstants.Version,
        ["ble"],
        LastErrorMessage: error,
        Timestamp: DateTimeOffset.UtcNow,
        Metadata: new Dictionary<string, string> { ["publicKey"] = _encryptor.PublicKeyHex });

    private void SweepOfflineDevices(WorkloadSessionClient client, CancellationToken ct)
    {
        var wentOffline = _devices.Sweep(TimeSpan.FromMinutes(_options.OfflineTimeoutMinutes), DateTimeOffset.UtcNow);

        foreach (var state in wentOffline)
        {
            if (_options.RawAdvertisementLogging)
            {
                _logger.LogInformation("Device went offline");
            }

            client.PublishAsync(state, ct);
        }
    }

    private void WarnWhenFull()
    {
        var refused = _devices.TakeRefused();
        if (refused && !_full)
        {
            _logger.LogWarning("The adapter tracks {Limit} devices, its limit, and ignores every other one until a tracked device has gone offline. A device Reeve already knows can be among the ignored and then keeps its last state. Raise the minimum RSSI to ignore distant devices.",
                _options.MaxTrackedDevices);
        }

        _full = refused;
    }

    private void SaveDevices()
    {
        if (_devices.TakeUnsaved() is not { } devices) return;
        try
        {
            _deviceStore.Save(devices);
            _saveFailed = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _devices.MarkUnsaved();
            if (_saveFailed) return;
            _saveFailed = true;
            _logger.LogError(ex, "The list of announced devices cannot be saved; the adapter keeps trying. If the adapter restarts now, a device that is never heard again keeps its last state in Reeve.");
        }
    }

    public void OnSessionEstablished() =>
        _logger.LogInformation("Workload session established with the gateway (instance {InstanceId}).", _instanceId);

    public void OnSnapshotSent(SnapshotPayload snapshot)
    {
        _devices.Connected = true;
        _logger.LogInformation("Pushed snapshot: {Devices} device(s), {States} state(s).", snapshot.Devices.Count, snapshot.States.Count);
        _bleDiscoveryHook?.ForgetAnnounced();
        if (_client is { } client) PublishRadioHealth(client);
    }

    public void OnConnectFailed(Exception exception) =>
        _logger.LogWarning(exception, "Gateway connect attempt failed; will retry with backoff.");

    public void OnSessionFaulted(Exception exception) =>
        _logger.LogWarning(exception, "Workload session ended; will reconnect.");

    public void OnReconnectScheduled(int attempt, TimeSpan delay)
    {
        _devices.Connected = false;
        _logger.LogInformation("Reconnect scheduled (attempt {Attempt}) in {DelayMs} ms.", attempt, (int)delay.TotalMilliseconds);
    }

    public void OnReauthRequested(string? reason) =>
        _logger.LogInformation("Gateway requested reauth ({Reason}); reconnecting with a freshly-read token.", reason ?? "no reason");

    public void OnServerClose(string? reason) =>
        _logger.LogInformation("Gateway closed the session ({Reason}).", reason ?? "no reason");

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        SaveDevices();

        _adapterClient.AdvertisementReceived -= OnAdvertisementReceived;
        _adapterClient.ScanLost -= OnScanLost;
        _advertisementChannel.Writer.TryComplete();

        try
        {
            await _adapterClient.StopDiscoveryAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error stopping BLE discovery");
        }

        _bleDiscoveryHook?.Dispose();
    }
}
