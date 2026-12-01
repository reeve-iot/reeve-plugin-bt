namespace Reeve.Adapters.Bluetooth;

/// <summary>
/// Widens telemetry values to the scalar types the gateway protocol's source-generated JSON context knows.
/// </summary>
/// <remarks>
/// The protocol serialises <c>object</c>-typed values through <c>AdapterProtocolJsonContext</c>. Under Native AOT the
/// reflection fallback is off, so a value of a type the context does not list (short, ushort, uint, byte, ...) throws
/// <see cref="NotSupportedException"/> at publish time, with no build warning. Decoders hand out such types
/// (MiBeacon illuminance is a uint, conductivity a ushort), so every value is widened before it leaves the adapter.
/// </remarks>
internal static class ProtocolValues
{
    public static Dictionary<string, object> Normalize(IEnumerable<KeyValuePair<string, object>> values)
    {
        var normalized = new Dictionary<string, object>();
        foreach (var (key, value) in values)
        {
            normalized[key] = Normalize(value);
        }

        return normalized;
    }

    public static object Normalize(object value) => value switch
    {
        byte b => (int)b,
        sbyte b => (int)b,
        short s => (int)s,
        ushort s => (int)s,
        uint u => (long)u,
        ulong u when u <= long.MaxValue => (long)u,
        ulong u => (double)u,
        float f => (double)f,
        _ => value,
    };
}
