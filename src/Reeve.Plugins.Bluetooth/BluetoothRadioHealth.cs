using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Bluetooth;

internal sealed record BluetoothRadioHealthReport(string InstanceId, string Status, string? LastError, DateTimeOffset Timestamp);

public sealed partial class BluetoothPlugin : IAdapterDataFrameIngestor
{
    public const string RadioHealthDataKind = "bluetooth.radio-health";

    private const string RadioOnline = "online";

    private readonly ConcurrentDictionary<string, BluetoothRadioHealthReport> _radioHealth = new(StringComparer.Ordinal);

    public Task IngestAdapterDataFrameAsync(string dataKind, string payloadJson, CancellationToken cancellationToken = default)
    {
        if (dataKind != RadioHealthDataKind)
            return Task.CompletedTask;

        try
        {
            ApplyRadioHealth(payloadJson);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Bluetooth plugin: dropping an unreadable '{Kind}' frame", dataKind);
        }

        return Task.CompletedTask;
    }

    private void ApplyRadioHealth(string payloadJson)
    {
        var report = Bind(payloadJson, ObservationJson.BluetoothRadioHealthReport);
        if (string.IsNullOrEmpty(report.InstanceId) || string.IsNullOrEmpty(report.Status))
            throw new JsonException($"A '{RadioHealthDataKind}' frame carried no instance id or status.");

        _radioHealth.AddOrUpdate(report.InstanceId, report,
            (_, held) => report.Timestamp >= held.Timestamp ? report : held);
    }

    private BluetoothRadioHealthReport? DegradedRadio() =>
        _radioHealth.Values
            .Where(r => !string.Equals(r.Status, RadioOnline, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.Timestamp)
            .FirstOrDefault();
}
