using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Adapters.Protocol;

namespace Reeve.Adapters.Bluetooth;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(BluetoothRadioHealth))]
internal sealed partial class AdapterJsonContext : JsonSerializerContext;
