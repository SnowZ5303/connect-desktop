// Dono: g15. Protobuf mínimo escrito à mão para o protocolo Android TV Remote v2:
// varint, campos length-delimited (string, bytes, mensagem aninhada) e prefixo de tamanho em varint.
using System.Text;

namespace ConnectDesktop.Core.Tv.AndroidTv;

/// <summary>Funções básicas de codificação: varint e prefixo de tamanho.</summary>
public static class AndroidTvProto
{
    /// <summary>Tamanho máximo aceito de uma mensagem prefixada (proteção contra dados inválidos).</summary>
    public const int MaxMessageSize = 1 << 20;

    /// <summary>Escreve um varint (base 128, bit mais alto = continua).</summary>
    public static void WriteVarint(Stream stream, ulong value)
    {
        while (value >= 0x80)
        {
            stream.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }
        stream.WriteByte((byte)value);
    }

    /// <summary>Lê um varint a partir de <paramref name="pos"/> e avança a posição.</summary>
    public static ulong ReadVarint(byte[] data, ref int pos)
    {
        ulong result = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            if (pos >= data.Length)
                throw new InvalidDataException("Varint truncado.");
            byte b = data[pos++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return result;
        }
        throw new InvalidDataException("Varint grande demais.");
    }

    /// <summary>Lê um varint de um stream, um byte por vez.</summary>
    public static async Task<ulong> ReadVarintAsync(Stream stream, CancellationToken ct)
    {
        ulong result = 0;
        var one = new byte[1];
        for (int shift = 0; shift < 64; shift += 7)
        {
            await stream.ReadExactlyAsync(one, ct);
            byte b = one[0];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return result;
        }
        throw new InvalidDataException("Varint grande demais.");
    }

    /// <summary>Devolve o payload precedido pelo seu tamanho em varint (formato do Android TV Remote).</summary>
    public static byte[] WithLengthPrefix(byte[] payload)
    {
        using var ms = new MemoryStream();
        WriteVarint(ms, (ulong)payload.Length);
        ms.Write(payload);
        return ms.ToArray();
    }

    /// <summary>Lê uma mensagem prefixada pelo tamanho em varint.</summary>
    public static async Task<byte[]> ReadLengthPrefixedAsync(Stream stream, CancellationToken ct)
    {
        ulong length = await ReadVarintAsync(stream, ct);
        if (length > MaxMessageSize)
            throw new InvalidDataException($"Mensagem grande demais: {length} bytes.");
        var buffer = new byte[(int)length];
        await stream.ReadExactlyAsync(buffer, ct);
        return buffer;
    }
}

/// <summary>Escrita de campos protobuf (wire types 0 = varint e 2 = length-delimited).</summary>
public sealed class ProtoWriter
{
    private readonly MemoryStream _ms = new();

    /// <summary>Campo int32 (negativos ocupam 10 bytes, como no protobuf).</summary>
    public ProtoWriter WriteInt32(int field, int value)
    {
        WriteTag(field, 0);
        AndroidTvProto.WriteVarint(_ms, unchecked((ulong)(long)value));
        return this;
    }

    /// <summary>Campo bool (varint 0 ou 1).</summary>
    public ProtoWriter WriteBool(int field, bool value)
    {
        WriteTag(field, 0);
        AndroidTvProto.WriteVarint(_ms, value ? 1UL : 0UL);
        return this;
    }

    /// <summary>Campo string em UTF-8.</summary>
    public ProtoWriter WriteString(int field, string value) => WriteBytes(field, Encoding.UTF8.GetBytes(value));

    /// <summary>Campo bytes (também usado para mensagens aninhadas já codificadas).</summary>
    public ProtoWriter WriteBytes(int field, byte[] value)
    {
        WriteTag(field, 2);
        AndroidTvProto.WriteVarint(_ms, (ulong)value.Length);
        _ms.Write(value, 0, value.Length);
        return this;
    }

    /// <summary>Mensagem aninhada (campo length-delimited).</summary>
    public ProtoWriter WriteMessage(int field, ProtoWriter inner) => WriteBytes(field, inner.ToArray());

    public byte[] ToArray() => _ms.ToArray();

    private void WriteTag(int field, int wireType) =>
        AndroidTvProto.WriteVarint(_ms, (ulong)((field << 3) | wireType));
}

/// <summary>Um campo lido de uma mensagem protobuf. Varint nos wire types 0; Bytes nos wire types 1, 2 e 5.</summary>
public sealed record ProtoField(int Number, int WireType, ulong Varint, byte[]? Bytes);

/// <summary>Mensagem protobuf lida campo a campo. Campos desconhecidos são mantidos e ignorados pelos getters.</summary>
public sealed class ProtoMessage
{
    private readonly List<ProtoField> _fields;

    private ProtoMessage(List<ProtoField> fields) => _fields = fields;

    /// <summary>Lê todos os campos de um buffer protobuf.</summary>
    public static ProtoMessage Parse(byte[] data)
    {
        var fields = new List<ProtoField>();
        int pos = 0;
        while (pos < data.Length)
        {
            ulong tag = AndroidTvProto.ReadVarint(data, ref pos);
            int number = (int)(tag >> 3);
            int wireType = (int)(tag & 7);
            if (number == 0)
                throw new InvalidDataException("Campo protobuf inválido (número 0).");

            if (wireType == 0)
            {
                ulong value = AndroidTvProto.ReadVarint(data, ref pos);
                fields.Add(new ProtoField(number, 0, value, null));
            }
            else if (wireType == 2)
            {
                ulong length = AndroidTvProto.ReadVarint(data, ref pos);
                fields.Add(new ProtoField(number, 2, 0, ReadRaw(data, ref pos, length)));
            }
            else if (wireType == 1)
            {
                fields.Add(new ProtoField(number, 1, 0, ReadRaw(data, ref pos, 8)));
            }
            else if (wireType == 5)
            {
                fields.Add(new ProtoField(number, 5, 0, ReadRaw(data, ref pos, 4)));
            }
            else
            {
                throw new InvalidDataException($"Wire type não suportado: {wireType}.");
            }
        }
        return new ProtoMessage(fields);
    }

    /// <summary>Todas as ocorrências de um campo (campos repetidos).</summary>
    public IEnumerable<ProtoField> All(int number) => _fields.Where(f => f.Number == number);

    /// <summary>Primeiro valor int32 do campo, ou null se ausente.</summary>
    public int? Int32(int number) => First(number) is { WireType: 0 } f ? unchecked((int)f.Varint) : null;

    /// <summary>Primeiro valor bool do campo (false se ausente).</summary>
    public bool Bool(int number) => First(number) is { WireType: 0 } f && f.Varint != 0;

    /// <summary>Primeiro valor string do campo, ou null se ausente.</summary>
    public string? String(int number) => Bytes(number) is { } b ? Encoding.UTF8.GetString(b) : null;

    /// <summary>Primeiro valor bytes do campo, ou null se ausente.</summary>
    public byte[]? Bytes(int number) => First(number) is { WireType: 2 } f ? f.Bytes : null;

    /// <summary>Primeira mensagem aninhada do campo, ou null se ausente.</summary>
    public ProtoMessage? Message(int number) => Bytes(number) is { } b ? Parse(b) : null;

    private ProtoField? First(int number)
    {
        foreach (var field in _fields)
        {
            if (field.Number == number)
                return field;
        }
        return null;
    }

    private static byte[] ReadRaw(byte[] data, ref int pos, ulong count)
    {
        if (count > (ulong)(data.Length - pos))
            throw new InvalidDataException("Mensagem protobuf truncada.");
        var result = data.AsSpan(pos, (int)count).ToArray();
        pos += (int)count;
        return result;
    }
}
