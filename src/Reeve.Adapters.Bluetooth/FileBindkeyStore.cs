using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Reeve.Ble.Decoding;

namespace Reeve.Adapters.Bluetooth;

public class FileBindkeyStore : IBindkeyStore
{
    private const int KeySize = 32;
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;

    private readonly string _filePath;
    private readonly byte[] _masterKey;
    private Dictionary<string, string> _encryptedKeys = new();
    private readonly object _lock = new();

    public FileBindkeyStore(IOptions<BluetoothAdapterOptions> options)
    {
        _filePath = options.Value.BindkeyStorePath;
        _masterKey = DeriveOrLoadMasterKey(_filePath + ".key");
        Load();
    }

    private static byte[] DeriveOrLoadMasterKey(string keyPath)
    {
        var dir = Path.GetDirectoryName(keyPath);
        if (dir != null && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        if (File.Exists(keyPath))
        {
            var raw = File.ReadAllBytes(keyPath);
            if (raw.Length == KeySize) return raw;
        }

        var key = new byte[KeySize];
        RandomNumberGenerator.Fill(key);
        File.WriteAllBytes(keyPath, key);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return key;
    }

    private void Load()
    {
        lock (_lock)
        {
            if (File.Exists(_filePath))
            {
                try
                {
                    var json = File.ReadAllText(_filePath);
                    _encryptedKeys = JsonSerializer.Deserialize(json, AdapterJsonContext.Default.DictionaryStringString) ?? new();
                }
                catch
                {
                    _encryptedKeys = new();
                }
            }
        }
    }

    private void Save()
    {
        lock (_lock)
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (dir != null && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(_encryptedKeys, AdapterJsonContext.Default.DictionaryStringString);
            var staged = _filePath + ".tmp";
            File.WriteAllText(staged, json);
            File.Move(staged, _filePath, overwrite: true);
        }
    }

    private string EncryptBindkey(byte[] bindkey)
    {
        var nonce = new byte[NonceSizeBytes];
        RandomNumberGenerator.Fill(nonce);
        var ciphertext = new byte[bindkey.Length];
        var tag = new byte[TagSizeBytes];
        using var aes = new AesGcm(_masterKey, TagSizeBytes);
        aes.Encrypt(nonce, bindkey, ciphertext, tag);
        var result = new byte[NonceSizeBytes + ciphertext.Length + TagSizeBytes];
        Buffer.BlockCopy(nonce, 0, result, 0, NonceSizeBytes);
        Buffer.BlockCopy(ciphertext, 0, result, NonceSizeBytes, ciphertext.Length);
        Buffer.BlockCopy(tag, 0, result, NonceSizeBytes + ciphertext.Length, TagSizeBytes);
        return Convert.ToBase64String(result);
    }

    private byte[] DecryptBindkey(string encryptedBase64)
    {
        var data = Convert.FromBase64String(encryptedBase64);
        var nonce = data[..NonceSizeBytes];
        var tag = data[^TagSizeBytes..];
        var ciphertext = data[NonceSizeBytes..^TagSizeBytes];
        var plaintext = new byte[ciphertext.Length];
        using var aes = new AesGcm(_masterKey, TagSizeBytes);
        aes.Decrypt(nonce, ciphertext, tag, plaintext);
        return plaintext;
    }

    public byte[]? GetBindkey(string address)
    {
        lock (_lock)
        {
            if (_encryptedKeys.TryGetValue(address.ToLowerInvariant(), out var enc))
            {
                return DecryptBindkey(enc);
            }
            return null;
        }
    }

    public void SetBindkey(string address, byte[] bindkey)
    {
        lock (_lock)
        {
            _encryptedKeys[address.ToLowerInvariant()] = EncryptBindkey(bindkey);
            Save();
        }
    }

    public void RemoveBindkey(string address)
    {
        lock (_lock)
        {
            if (_encryptedKeys.Remove(address.ToLowerInvariant()))
                Save();
        }
    }
}
