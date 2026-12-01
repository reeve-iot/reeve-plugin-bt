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
            RestrictToOwner(keyPath);
            var raw = File.ReadAllBytes(keyPath);
            if (raw.Length == KeySize) return raw;
        }

        var key = new byte[KeySize];
        RandomNumberGenerator.Fill(key);
        WriteOwnerOnly(keyPath, key);
        return key;
    }

    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    // A store written by an earlier version may have been created with the process umask, and before 1.2.0 it was
    // written by root. Reeve hands a root-owned store to the adapter's group (privileges.fsGroup) as 0660, which the
    // adapter, not being the owner, cannot narrow; it rewrites the file instead, so that it becomes the adapter's own
    // and readable by its owner only. It is best effort: on a read-only or root-squashed volume the store still loads.
    internal static void RestrictToOwner(string path)
    {
        if (OperatingSystem.IsWindows())
            return;

        try
        {
            if ((File.GetUnixFileMode(path) & ~OwnerOnly) == 0)
                return;
            File.SetUnixFileMode(path, OwnerOnly);
            return;
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (IOException)
        {
            return;
        }

        try
        {
            WriteOwnerOnly(path, File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // The master key and the store are created readable by their owner alone from the first byte, rather than
    // created with the process umask and narrowed afterwards. The data is staged in a fresh file and moved into
    // place, so a partial write never replaces a good file.
    internal static void WriteOwnerOnly(string path, ReadOnlySpan<byte> contents)
    {
        var staged = path + ".tmp";
        File.Delete(staged);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = OwnerOnly;

        using (var stream = new FileStream(staged, options))
        {
            stream.Write(contents);
            stream.Flush(flushToDisk: true);
        }

        File.Move(staged, path, overwrite: true);
    }

    private void Load()
    {
        lock (_lock)
        {
            if (File.Exists(_filePath))
            {
                RestrictToOwner(_filePath);
                // A store the adapter cannot read fails the start rather than loading empty: the next save would
                // otherwise replace every stored key. A corrupt store loads empty, as before.
                var json = File.ReadAllText(_filePath);
                try
                {
                    _encryptedKeys = JsonSerializer.Deserialize(json, AdapterJsonContext.Default.DictionaryStringString) ?? new();
                }
                catch (JsonException)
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
            var json = JsonSerializer.SerializeToUtf8Bytes(_encryptedKeys, AdapterJsonContext.Default.DictionaryStringString);
            WriteOwnerOnly(_filePath, json);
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
