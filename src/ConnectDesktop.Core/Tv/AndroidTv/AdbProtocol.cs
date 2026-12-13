// Dono: g16. Protocolo ADB sobre TCP: cabeçalho de 24 bytes, comandos, chave pública no formato Android e leitura de mensagens.
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace ConnectDesktop.Core.Tv.AndroidTv;

/// <summary>Mensagem ADB: comando, dois argumentos e payload.</summary>
internal readonly record struct AdbMessage(uint Command, uint Arg0, uint Arg1, byte[] Data);

/// <summary>Erro de protocolo ADB (cabeçalho inválido, handshake recusado etc.).</summary>
internal sealed class AdbProtocolException : Exception
{
    public AdbProtocolException(string message) : base(message)
    {
    }
}

/// <summary>Constantes e codificação do protocolo ADB (versão antiga, soma simples como checksum).</summary>
internal static class AdbProtocol
{
    public const uint Cnxn = 0x4e584e43;
    public const uint Auth = 0x48545541;
    public const uint Open = 0x4e45504f;
    public const uint Okay = 0x59414b4f;
    public const uint Clse = 0x45534c43;
    public const uint Wrte = 0x45545257;

    public const uint Version = 0x01000000;
    public const uint MaxData = 256 * 1024;
    public const int HeaderSize = 24;
    /// <summary>Limite do payload recebido: o servidor anuncia maxdata até 256 KB, então 1 MB basta com folga.</summary>
    public const int MaxPayloadSize = 1024 * 1024;

    public const uint AuthToken = 1;
    public const uint AuthSignature = 2;
    public const uint AuthRsaPublicKey = 3;

    private const int PublicKeyWords = 64;
    private const int PublicKeyBytes = 4 + 4 + 256 + 256 + 4;
    private const uint PublicExponent = 65537;

    /// <summary>Checksum antigo do ADB: soma dos bytes do payload.</summary>
    public static uint Checksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        foreach (var b in data)
            sum += b;
        return sum;
    }

    /// <summary>Monta a mensagem completa (cabeçalho + payload) pronta para envio.</summary>
    public static byte[] Encode(AdbMessage message)
    {
        var data = message.Data;
        var buffer = new byte[HeaderSize + data.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), message.Command);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4, 4), message.Arg0);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8, 4), message.Arg1);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(12, 4), (uint)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(16, 4), Checksum(data));
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(20, 4), message.Command ^ 0xFFFFFFFF);
        data.CopyTo(buffer, HeaderSize);
        return buffer;
    }

    /// <summary>Lê uma mensagem completa do fluxo. O checksum é aceito sem conferir; o magic é validado.</summary>
    public static async Task<AdbMessage> ReadMessageAsync(Stream stream, CancellationToken ct = default)
    {
        var header = new byte[HeaderSize];
        await stream.ReadExactlyAsync(header.AsMemory(), ct);

        uint command = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
        uint arg0 = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4, 4));
        uint arg1 = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4));
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12, 4));
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20, 4));

        if (magic != (command ^ 0xFFFFFFFF))
            throw new AdbProtocolException("Cabeçalho ADB inválido.");
        if (length > MaxPayloadSize)
            throw new AdbProtocolException($"Payload ADB grande demais: {length} bytes.");

        var data = length == 0 ? Array.Empty<byte>() : new byte[length];
        if (length > 0)
            await stream.ReadExactlyAsync(data.AsMemory(), ct);

        return new AdbMessage(command, arg0, arg1, data);
    }

    /// <summary>
    /// Chave pública no formato Android (struct RSAPublicKey em little-endian, 524 bytes) em base64.
    /// Exige RSA de exatamente 2048 bits (módulo de 256 bytes).
    /// </summary>
    public static string EncodePublicKey(RSA rsa)
    {
        ArgumentNullException.ThrowIfNull(rsa);
        var parameters = rsa.ExportParameters(false);
        if (parameters.Modulus is null || parameters.Modulus.Length != 256)
            throw new ArgumentException("A chave precisa ser RSA de 2048 bits.", nameof(rsa));

        var n = new BigInteger(parameters.Modulus, isUnsigned: true, isBigEndian: true);
        uint n0 = (uint)(n & uint.MaxValue);
        // n0inv = -1 / n[0] mod 2^32
        uint n0inv = unchecked(0u - ModInverse32(n0));
        // rr = (2^2048)^2 mod n = 2^4096 mod n
        var rr = BigInteger.ModPow(2, 4096, n);

        var buffer = new byte[PublicKeyBytes];
        var span = buffer.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(0, 4), PublicKeyWords);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), n0inv);
        WriteLittleEndian(n, span.Slice(8, 256));
        WriteLittleEndian(rr, span.Slice(264, 256));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(520, 4), PublicExponent);
        return Convert.ToBase64String(buffer);
    }

    /// <summary>Inverso de um inteiro ímpar módulo 2^32 (iteração de Newton).</summary>
    private static uint ModInverse32(uint odd)
    {
        unchecked
        {
            uint x = odd; // correto em 3 bits para n ímpar
            for (int i = 0; i < 5; i++)
                x *= 2u - odd * x;
            return x;
        }
    }

    private static void WriteLittleEndian(BigInteger value, Span<byte> destination)
    {
        destination.Clear();
        var raw = value.ToByteArray(isUnsigned: true, isBigEndian: false);
        raw.AsSpan().CopyTo(destination);
    }
}
