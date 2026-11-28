using System.Text.Json.Serialization;

namespace Reeve.Adapters.Bluetooth;

internal sealed record BluetoothRadioHealth(
    [property: JsonPropertyName("instanceId")] string InstanceId,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("lastError")] string? LastError,
    [property: JsonPropertyName("timestamp")] DateTimeOffset Timestamp)
{
    public const string DataKind = "bluetooth.radio-health";
    public const string Online = "online";
    public const string Degraded = "degraded";
}
