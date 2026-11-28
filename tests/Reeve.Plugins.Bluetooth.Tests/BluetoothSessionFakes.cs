using System.Collections.Concurrent;
using System.Text.Json;
using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Bluetooth.Tests;

internal sealed class FakeWorkloadCommandSender : IWorkloadCommandSender
{
    public sealed record SentCommand(string WorkloadId, AdapterCommand Command);

    private readonly ConcurrentQueue<SentCommand> _sent = new();
    public IReadOnlyList<SentCommand> Sent => _sent.ToArray();

    public WorkloadCommandDispatch NextResult { get; set; } =
        new(WorkloadCommandDispatchOutcome.Delivered, Matched: 1, Delivered: 1, Failed: 0);

    public Exception? Throw { get; set; }

    public ValueTask<WorkloadCommandDispatch> SendAdapterCommandAsync(string workloadId, AdapterCommand command, CancellationToken cancellationToken)
    {
        if (Throw is not null) throw Throw;
        _sent.Enqueue(new SentCommand(workloadId, command));
        return ValueTask.FromResult(NextResult);
    }

    public Task<WorkloadCommandAwaitResult> SendAdapterCommandAndAwaitAsync(string workloadId, AdapterCommand command, TimeSpan timeout, CancellationToken cancellationToken)
        => throw new NotSupportedException("The Bluetooth plugin does not await adapter command responses.");

    public (bool Found, string? Ciphertext) LastConfigureCiphertext(string externalId)
    {
        foreach (var s in _sent.Reverse())
        {
            if (s.Command.CommandKind != "configure" || s.Command.PayloadJson is null) continue;
            using var doc = JsonDocument.Parse(s.Command.PayloadJson);
            if (doc.RootElement.TryGetProperty("externalId", out var eid) && eid.GetString() == externalId)
            {
                var ct = doc.RootElement.TryGetProperty("bindkeyCiphertext", out var c) && c.ValueKind == JsonValueKind.String
                    ? c.GetString()
                    : null;
                return (true, ct);
            }
        }
        return (false, null);
    }

    public (bool Found, string? Ciphertext) LastSetConfigureFor(string externalId)
    {
        foreach (var s in _sent.Reverse())
        {
            if (s.Command.CommandKind != "configure" || s.Command.PayloadJson is null) continue;
            using var doc = JsonDocument.Parse(s.Command.PayloadJson);
            if (doc.RootElement.TryGetProperty("externalId", out var eid) && eid.GetString() == externalId
                && doc.RootElement.TryGetProperty("bindkeyCiphertext", out var c) && c.ValueKind == JsonValueKind.String)
            {
                return (true, c.GetString());
            }
        }
        return (false, null);
    }
}

internal static class BleState
{
    public static DeviceStateMessage WithAdapterKey(string sourceId, string adapterPubKeyHex, params (string Key, object Value)[] telemetry)
    {
        var dict = new Dictionary<string, object> { [BluetoothPlugin.AdapterPublicKeyStateKey] = adapterPubKeyHex };
        foreach (var (k, v) in telemetry) dict[k] = v;
        return new DeviceStateMessage(sourceId, dict, Timestamp: DateTimeOffset.UtcNow);
    }
}
