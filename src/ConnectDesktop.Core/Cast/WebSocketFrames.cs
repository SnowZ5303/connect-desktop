using System.Security.Cryptography;
using System.Text;

namespace ConnectDesktop.Core.Cast;

/// <summary>Quadros WebSocket mínimos (RFC 6455) usados pelo <see cref="ScreenCastServer"/>.</summary>
internal static class WebSocketFrames
{
    private const string HandshakeGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private const int MaxClientPayload = 64 * 1024;

    /// <summary>Calcula o Sec-WebSocket-Accept a partir do Sec-WebSocket-Key do cliente.</summary>
    public static string AcceptKey(string clientKey)
    {
        byte[] hash = SHA1.HashData(Encoding.ASCII.GetBytes(clientKey + HandshakeGuid));
        return Convert.ToBase64String(hash);
    }

    /// <summary>Cabeçalho de quadro binário final, sem máscara (servidor para cliente).</summary>
    public static byte[] BinaryHeader(int length)
    {
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
        if (length < 126) return new byte[] { 0x82, (byte)length };
        if (length < 65536) return new byte[] { 0x82, 126, (byte)(length >> 8), (byte)length };
        return new byte[] { 0x82, 127, 0, 0, 0, 0, (byte)(length >> 24), (byte)(length >> 16), (byte)(length >> 8), (byte)length };
    }

    /// <summary>
    /// Lê um quadro do cliente (sempre mascarado). Devolve null quando o stream termina.
    /// Lança <see cref="InvalidDataException"/> para payload acima de 64 KB ou quadro sem máscara.
    /// </summary>
    public static async Task<(int opcode, byte[] payload)?> ReadClientFrameAsync(Stream s, CancellationToken ct)
    {
        try
        {
            byte[] head = new byte[2];
            await s.ReadExactlyAsync(head, ct);
            int opcode = head[0] & 0x0F;
            bool masked = (head[1] & 0x80) != 0;
            ulong length = (ulong)(head[1] & 0x7F);

            if (length == 126)
            {
                byte[] ext = new byte[2];
                await s.ReadExactlyAsync(ext, ct);
                length = (ulong)((ext[0] << 8) | ext[1]);
            }
            else if (length == 127)
            {
                byte[] ext = new byte[8];
                await s.ReadExactlyAsync(ext, ct);
                length = 0;
                foreach (byte b in ext) length = (length << 8) | b;
            }

            if (length > MaxClientPayload) throw new InvalidDataException("Quadro do cliente maior que 64 KB.");
            if (!masked) throw new InvalidDataException("Quadro do cliente sem máscara.");

            byte[] mask = new byte[4];
            await s.ReadExactlyAsync(mask, ct);
            byte[] payload = new byte[(int)length];
            await s.ReadExactlyAsync(payload, ct);
            for (int i = 0; i < payload.Length; i++) payload[i] ^= mask[i & 3];
            return (opcode, payload);
        }
        catch (EndOfStreamException)
        {
            return null;
        }
    }

    /// <summary>Quadro de fechamento sem código de status.</summary>
    public static byte[] CloseFrame() => new byte[] { 0x88, 0x00 };
}
