using System.Security.Cryptography;
using AwesomeAssertions;
using Xunit;

namespace Reeve.Ble.Decoding.Tests;

public class CryptoUtilsTests
{
    [Fact]
    public void DecryptAesCcm_RoundTripsAnEncryptedPayload()
    {
        var key = Convert.FromHexString("e9ea895fac7cca6d30532432a516f3a8");
        var nonce = new byte[12];
        RandomNumberGenerator.Fill(nonce);
        var plaintext = new byte[] { 0x06, 0x10, 0x02, 0xC3, 0x01 };
        var aad = new byte[] { 0x11 };

        var ciphertext = new byte[plaintext.Length];
        var mic = new byte[4];
        using (var aes = new AesCcm(key))
        {
            aes.Encrypt(nonce, plaintext, ciphertext, mic, aad);
        }

        var decrypted = CryptoUtils.DecryptAesCcm(ciphertext, key, nonce, aad, mic);

        decrypted.Should().Equal(plaintext);
    }

    [Fact]
    public void DecryptAesCcm_WrongMic_Throws()
    {
        var key = new byte[16];
        var nonce = new byte[12];
        var ciphertext = new byte[] { 0x01, 0x02, 0x03 };
        var badMic = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };

        var act = () => CryptoUtils.DecryptAesCcm(ciphertext, key, nonce, [0x11], badMic);

        act.Should().Throw<CryptographicException>();
    }
}
