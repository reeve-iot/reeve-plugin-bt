namespace Reeve.Adapters.Bluetooth;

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
        ulong u => checked((long)u),
        float f => (double)f,
        _ => value,
    };
}
