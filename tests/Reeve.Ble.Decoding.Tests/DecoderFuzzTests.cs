using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Reeve.Ble.Decoding.Tests;

public class DecoderFuzzTests
{
    private const string MiUuid = "0000fe95-0000-1000-8000-00805f9b34fb";
    private const string BTHomeUuid = "0000fcd2-0000-1000-8000-00805f9b34fb";

    private static readonly byte[] ValidBTHome = [0x40, 0x01, 0x61, 0x02, 0xC4, 0x09, 0x03, 0x8E, 0x16];
    private static readonly byte[] ValidMiBeacon = [0x40, 0x20, 0x5B, 0x05, 0x01, 0x0D, 0x10, 0x04, 0xFA, 0x00, 0xD3, 0x01];
    private static readonly byte[] EncryptedMiBeacon = [0x58, 0x58, 0x5B, 0x05, 0x50, 0xF4, 0x83, 0x02, 0x38, 0xC1, 0xA4, 0x95, 0xEF, 0x58, 0x76, 0x3C, 0x26, 0x00, 0x00, 0x00, 0x97, 0xE7, 0xD9, 0x3C];

    public static TheoryData<string> Decoders => ["BTHome", "MiBeacon"];

    [Theory]
    [MemberData(nameof(Decoders))]
    public void Decode_NeverThrows_OnTruncatedOrRandomServiceData(string decoderName)
    {
        var (decoder, uuid) = Create(decoderName);

        foreach (var payload in Payloads())
        {
            var adv = Adv(uuid, payload);
            var decode = () => decoder.Decode(adv);
            decode.Should().NotThrow($"payload {Convert.ToHexString(payload)} must decode or yield nothing");
        }
    }

    private static (IBleDecoder Decoder, string Uuid) Create(string name)
    {
        if (name == "BTHome") return (new BTHomeDecoder(), BTHomeUuid);

        var keys = Substitute.For<IBindkeyStore>();
        keys.GetBindkey(Arg.Any<string>()).Returns(new byte[16]);
        return (new MiBeaconDecoder(keys, NullLogger<MiBeaconDecoder>.Instance), MiUuid);
    }

    private static IEnumerable<byte[]> Payloads()
    {
        foreach (var valid in new[] { ValidBTHome, ValidMiBeacon, EncryptedMiBeacon })
        {
            for (var len = 0; len <= valid.Length; len++) yield return valid[..len];
        }

        var random = new Random(20260923);
        for (var i = 0; i < 20_000; i++)
        {
            var payload = new byte[random.Next(0, 40)];
            random.NextBytes(payload);
            if (payload.Length > 0 && i % 2 == 0) payload[0] = (byte)(0x40 | (payload[0] & 0x1E));
            yield return payload;
        }
    }

    private static BluetoothAdvertisement Adv(string uuid, byte[] data) => new(
        "A4:C1:38:02:83:F4", null, -60, new Dictionary<ushort, byte[]>(),
        new Dictionary<string, byte[]> { [uuid] = data }, DateTimeOffset.UtcNow);
}
