using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol;
using Reeve.Discovery.Contracts;
using Reeve.Ble.Decoding;

namespace Reeve.Adapters.Bluetooth.Discovery;

public sealed class BleDiscoveryHook : IAsyncDisposable, IDisposable
{
    private const int ChannelCapacity = 256;
    internal const int SeenCapacity = 4096;

    private readonly IBluetoothAdapterClient _adapterClient;
    private readonly ILogger<BleDiscoveryHook> _logger;

    private Func<DiscoveredDeviceMessage, bool>? _publish;

    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _seenLock = new();

    private readonly Channel<BluetoothAdvertisement> _channel;
    private readonly Task _workerTask;
    private readonly CancellationTokenSource _workerCts = new();

    private int _queued;
    private int _disposed;

    public BleDiscoveryHook(
        IBluetoothAdapterClient adapterClient,
        ILogger<BleDiscoveryHook> logger)
    {
        _adapterClient = adapterClient;
        _logger = logger;

        _channel = Channel.CreateBounded<BluetoothAdvertisement>(
            new BoundedChannelOptions(ChannelCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });

        _workerTask = RunWorkerAsync(_workerCts.Token);

        _adapterClient.AdvertisementReceived += OnAdvertisementReceived;
    }

    public void SetPublishDelegate(Func<DiscoveredDeviceMessage, bool> publish)
    {
        _publish = publish;
    }

    public async Task FlushPendingAsync(CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

        while (Volatile.Read(ref _queued) > 0)
        {
            await Task.Delay(1, timeoutCts.Token);
        }
    }

    private void OnAdvertisementReceived(object? sender, BleSighting sighting)
    {
        if (!sighting.StableAddress) return;

        var adv = sighting.Advertisement;
        bool isNew;
        lock (_seenLock)
        {
            if (_seen.Count >= SeenCapacity && !_seen.Contains(adv.Address))
            {
                _seen.Clear();
            }

            isNew = _seen.Add(adv.Address);
        }

        if (!isNew) return;

        Interlocked.Increment(ref _queued);
        _channel.Writer.TryWrite(adv);
    }

    private async Task RunWorkerAsync(CancellationToken ct)
    {
        await foreach (var adv in _channel.Reader.ReadAllAsync(ct))
        {
            try
            {
                PublishBleDiscovery(adv);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error publishing BLE discovery candidate");
            }
            finally
            {
                Interlocked.Decrement(ref _queued);
            }
        }
    }

    private void PublishBleDiscovery(BluetoothAdvertisement adv)
    {
        var publish = _publish;
        if (publish == null)
        {
            _logger.LogDebug("BLE discovery hook: publish delegate not set; skipping candidate");
            return;
        }

        var identifierHash = ComputeIdentifierHash(adv.Address);

        var manufacturerDataHex = adv.ManufacturerData
            .ToDictionary(
                kvp => kvp.Key.ToString(),
                kvp => (object)Convert.ToHexString(kvp.Value));

        var serviceUuids = adv.ServiceData.Keys.ToArray();

        var metadata = new Dictionary<string, object>
        {
            [EnvelopeMetadataKeys.BleAddress] = "redacted-see-debug-log",
            [EnvelopeMetadataKeys.BleRssi] = (int)adv.Rssi,
            [EnvelopeMetadataKeys.BleManufacturerData] = manufacturerDataHex,
            [EnvelopeMetadataKeys.BleServiceUuids] = serviceUuids
        };

        if (!string.IsNullOrEmpty(adv.Name))
        {
            metadata[EnvelopeMetadataKeys.BleName] = adv.Name;
        }

        _logger.LogDebug("BLE discovery: mac={Mac} rssi={Rssi} name={Name}", adv.Address, adv.Rssi, ForLog(adv.Name));
        _logger.LogInformation("BLE discovery candidate detected: type=ble identifierHash={Hash}", identifierHash);

        var discovery = new DiscoveredDeviceMessage(
            ExternalId: identifierHash,
            Vendor: "Unknown",
            ProductId: null,
            Model: null,
            FriendlyName: adv.Name,
            Capabilities: ["ble-candidate"],
            Metadata: metadata);

        publish(discovery);
    }

    // A device's advertised name is chosen by whoever transmits it; line breaks and other control characters in it
    // would forge log lines.
    internal static string? ForLog(string? value)
    {
        if (value is null) return null;
        var chars = value.Length <= 248 ? value.ToCharArray() : value[..248].ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (char.IsControl(chars[i]) || char.GetUnicodeCategory(chars[i]) is System.Globalization.UnicodeCategory.Format
                    or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator)
                chars[i] = '?';
        }

        return new string(chars);
    }

    public static string ComputeIdentifierHash(string mac)
    {
        var bytes = Encoding.UTF8.GetBytes(mac.ToUpperInvariant());
        var hash = SHA256.HashData(bytes);
        return Convert.ToBase64String(hash, 0, 16)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    // The worker disposes the hook when it stops, and the DI container disposes the singleton again when the host
    // shuts down; the second call must be a no-op, or it cancels a disposed CTS and the process aborts on every stop.
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _adapterClient.AdvertisementReceived -= OnAdvertisementReceived;
        _channel.Writer.TryComplete();
        await _workerCts.CancelAsync();
        try { await _workerTask; } catch (OperationCanceledException) { }
        _workerCts.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _adapterClient.AdvertisementReceived -= OnAdvertisementReceived;
        _channel.Writer.TryComplete();
        _workerCts.Cancel();
        _workerCts.Dispose();
    }
}
