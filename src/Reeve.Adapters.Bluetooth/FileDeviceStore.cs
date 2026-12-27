using System.Text.Json;
using Microsoft.Extensions.Options;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;

namespace Reeve.Adapters.Bluetooth;

public sealed class FileDeviceStore(IOptions<BluetoothAdapterOptions> options, ILogger<FileDeviceStore> logger)
{
    internal const string FileName = "devices.json";

    private readonly string _filePath = Path.Combine(
        Path.GetDirectoryName(options.Value.BindkeyStorePath) ?? string.Empty, FileName);

    public SnapshotPayload Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return Empty;
            if (JsonSerializer.Deserialize(File.ReadAllBytes(_filePath), AdapterProtocolJsonContext.Default.SnapshotPayload)
                is { Devices: not null, States: not null } saved && IsUsable(saved))
            {
                return saved;
            }

            LogUnreadable(null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            LogUnreadable(ex);
        }

        return Empty;
    }

    public void Save(SnapshotPayload devices)
    {
        if (Path.GetDirectoryName(_filePath) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
        FileBindkeyStore.WriteOwnerOnly(_filePath,
            JsonSerializer.SerializeToUtf8Bytes(devices, AdapterProtocolJsonContext.Default.SnapshotPayload));
    }

    private static bool IsUsable(SnapshotPayload saved) =>
        saved.Devices.All(d => d is { ExternalId: not null, Vendor: not null })
        && saved.States.All(s => s is { ExternalId: not null, Telemetry: not null })
        && saved.Devices.DistinctBy(d => d.ExternalId).Count() == saved.Devices.Count
        && saved.States.DistinctBy(s => s.ExternalId).Count() == saved.States.Count;

    private static SnapshotPayload Empty => new([], []);

    private void LogUnreadable(Exception? exception) => logger.LogWarning(exception,
        "The list of announced devices in {Path} cannot be read. A device that is never heard again keeps its last state in Reeve; remove it there.",
        _filePath);
}
