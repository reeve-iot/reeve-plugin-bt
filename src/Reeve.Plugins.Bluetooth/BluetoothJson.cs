using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;

namespace Reeve.Plugins.Bluetooth;

internal sealed record BluetoothConfigureCommandPayload(
    [property: JsonPropertyName("externalId")] string ExternalId,
    [property: JsonPropertyName("bindkeyCiphertext")] string? BindkeyCiphertext);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web,
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(DeviceStateMessage))]
[JsonSerializable(typeof(DiscoveredDeviceMessage))]
[JsonSerializable(typeof(SnapshotPayload))]
[JsonSerializable(typeof(BluetoothObservationCheckpoint))]
[JsonSerializable(typeof(BluetoothRadioHealthReport))]
internal sealed partial class BluetoothObservationJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(BluetoothConfigureCommandPayload))]
[JsonSerializable(typeof(IDictionary<string, object>))]
[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(double[]))]
[JsonSerializable(typeof(object[]))]
[JsonSerializable(typeof(List<object>))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class BluetoothPayloadJsonContext : JsonSerializerContext;

internal static class BluetoothJson
{
    private const string ReflectionGuard =
        "The reflection resolver is added only when JsonSerializer.IsReflectionEnabledByDefault holds; trimmed and NativeAOT publishes turn it off.";

    public static JsonSerializerOptions PayloadOptions { get; } = CreatePayloadOptions();

    public static JsonTypeInfo<object> Object { get; } = (JsonTypeInfo<object>)PayloadOptions.GetTypeInfo(typeof(object));

    public static JsonTypeInfo<IDictionary<string, object>> Telemetry { get; } =
        (JsonTypeInfo<IDictionary<string, object>>)PayloadOptions.GetTypeInfo(typeof(IDictionary<string, object>));

    public static JsonTypeInfo<BluetoothConfigureCommandPayload> ConfigureCommand =>
        BluetoothPayloadJsonContext.Default.BluetoothConfigureCommandPayload;

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = ReflectionGuard)]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = ReflectionGuard)]
    private static JsonSerializerOptions CreatePayloadOptions()
    {
        var options = new JsonSerializerOptions();
        options.TypeInfoResolverChain.Add(BluetoothPayloadJsonContext.Default);
        if (JsonSerializer.IsReflectionEnabledByDefault)
            options.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver());
        options.MakeReadOnly();
        return options;
    }
}
