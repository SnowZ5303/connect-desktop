// Dono: g16. Testes do protocolo ADB: cabeçalho, magic, checksum e chave pública no formato Android.
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using ConnectDesktop.Core.Tv.AndroidTv;
using Xunit;

namespace ConnectDesktop.Core.Tests;

public sealed class AdbProtocolTests
{
    private static uint U32(byte[] bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));

    [Fact]
    public void Encode_CabecalhoTemComandoArgumentosTamanhoChecksumEMagic()
    {
        var bytes = AdbProtocol.Encode(new AdbMessage(AdbProtocol.Wrte, 1, 2, new byte[] { 1, 2, 3 }));

        Assert.Equal(24 + 3, bytes.Length);
        Assert.Equal(AdbProtocol.Wrte, U32(bytes, 0));
        Assert.Equal(1u, U32(bytes, 4));
        Assert.Equal(2u, U32(bytes, 8));
        Assert.Equal(3u, U32(bytes, 12));
        Assert.Equal(6u, U32(bytes, 16));
        Assert.Equal(AdbProtocol.Wrte ^ 0xFFFFFFFFu, U32(bytes, 20));
        Assert.Equal(new byte[] { 1, 2, 3 }, bytes[24..]);
    }

    [Fact]
    public void Encode_ComandoCnxnComecaComOsBytesCNXN()
    {
        var bytes = AdbProtocol.Encode(new AdbMessage(AdbProtocol.Cnxn, AdbProtocol.Version, AdbProtocol.MaxData, Array.Empty<byte>()));

        Assert.Equal("CNXN", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal(0x01000000u, U32(bytes, 4));
        Assert.Equal(256u * 1024u, U32(bytes, 8));
        Assert.Equal(0u, U32(bytes, 12));
    }

    [Fact]
    public void Checksum_SomaOsBytes()
    {
        Assert.Equal(510u, AdbProtocol.Checksum(new byte[] { 0xFF, 0xFF }));
        Assert.Equal(0u, AdbProtocol.Checksum(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public async Task ReadMessageAsync_LeOQueFoiCodificado()
    {
        var original = new AdbMessage(AdbProtocol.Okay, 10, 20, new byte[] { 9, 8, 7, 6 });
        var bytes = AdbProtocol.Encode(original);

        var read = await AdbProtocol.ReadMessageAsync(new MemoryStream(bytes));

        Assert.Equal(original.Command, read.Command);
        Assert.Equal(original.Arg0, read.Arg0);
        Assert.Equal(original.Arg1, read.Arg1);
        Assert.Equal(original.Data, read.Data);
    }

    [Fact]
    public async Task ReadMessageAsync_RecusaMagicInvalido()
    {
        var bytes = AdbProtocol.Encode(new AdbMessage(AdbProtocol.Clse, 1, 2, Array.Empty<byte>()));
        bytes[20] ^= 0x01;

        await Assert.ThrowsAsync<AdbProtocolException>(() => AdbProtocol.ReadMessageAsync(new MemoryStream(bytes)));
    }

    [Fact]
    public void EncodePublicKey_TemFormatoAndroidComValoresCorretos()
    {
        using var rsa = RSA.Create(2048);
        var raw = Convert.FromBase64String(AdbProtocol.EncodePublicKey(rsa));

        Assert.Equal(524, raw.Length);
        Assert.Equal(64u, U32(raw, 0));
        Assert.Equal(65537u, U32(raw, 520));

        var modulus = rsa.ExportParameters(false).Modulus!;
        var n = new BigInteger(modulus, isUnsigned: true, isBigEndian: true);
        Assert.Equal(n, new BigInteger(raw.AsSpan(8, 256), isUnsigned: true, isBigEndian: false));

        // n0inv * n[0] ≡ -1 (mod 2^32)
        uint n0 = (uint)(n & uint.MaxValue);
        uint n0inv = U32(raw, 4);
        Assert.Equal(uint.MaxValue, unchecked(n0inv * n0));

        // rr = (2^2048)^2 mod n
        var rr = new BigInteger(raw.AsSpan(264, 256), isUnsigned: true, isBigEndian: false);
        Assert.Equal(BigInteger.ModPow(2, 4096, n), rr);
    }
}
