namespace Reeve.Ble.Decoding;

public interface IBindkeyStore
{
    byte[]? GetBindkey(string address);
    void SetBindkey(string address, byte[] bindkey);
    void RemoveBindkey(string address);
}

public class InMemoryBindkeyStore : IBindkeyStore
{
    private readonly Dictionary<string, byte[]> _keys = new();

    public byte[]? GetBindkey(string address) => _keys.TryGetValue(address, out var key) ? key : null;
    public void SetBindkey(string address, byte[] bindkey) => _keys[address] = bindkey;
    public void RemoveBindkey(string address) => _keys.Remove(address);
}
