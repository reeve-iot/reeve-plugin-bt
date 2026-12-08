using System.Security.Cryptography;

namespace Reeve.Ble.Decoding;

public static class CryptoUtils
{
    public static byte[] DecryptAesCcm(byte[] ciphertext, byte[] key, byte[] nonce, byte[]? associatedData = null, byte[]? mic = null)
    {
        using var aes = new AesCcm(key);
        var plaintext = new byte[ciphertext.Length];
        aes.Decrypt(nonce, ciphertext, mic ?? Array.Empty<byte>(), plaintext, associatedData);
        return plaintext;
    }
}
