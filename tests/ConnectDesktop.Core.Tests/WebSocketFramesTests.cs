using System.Text;
using ConnectDesktop.Core.Cast;
using Xunit;

namespace ConnectDesktop.Core.Tests;

public sealed class WebSocketFramesTests
{
    [Fact]
    public void AcceptKey_segue_o_exemplo_da_RFC6455()
    {
        Assert.Equal("s3pPLMBiTxaQ9kYGzzhZRbK+xOo=", WebSocketFrames.AcceptKey("dGhlIHNhbXBsZSBub25jZQ=="));
    }

    [Theory]
    [InlineData(10, new byte[] { 0x82, 10 })]
    [InlineData(300, new byte[] { 0x82, 126, 0x01, 0x2C })]
    [InlineData(70000, new byte[] { 0x82, 127, 0, 0, 0, 0, 0, 0x01, 0x11, 0x70 })]
    public void BinaryHeader_usa_formato_curto_medio_e_longo(int length, byte[] expected)
    {
        Assert.Equal(expected, WebSocketFrames.BinaryHeader(length));
    }

    [Fact]
    public void CloseFrame_e_fechamento_sem_status()
    {
        Assert.Equal(new byte[] { 0x88, 0x00 }, WebSocketFrames.CloseFrame());
    }

    [Fact]
    public async Task ReadClientFrame_desfaz_a_mascara_de_quadro_curto()
    {
        byte[] text = Encoding.UTF8.GetBytes("{\"fps\":60}");
        using var stream = new MemoryStream(MaskedFrame(0x1, text));

        var frame = await WebSocketFrames.ReadClientFrameAsync(stream, CancellationToken.None);

        Assert.NotNull(frame);
        Assert.Equal(1, frame.Value.opcode);
        Assert.Equal(text, frame.Value.payload);
    }

    [Fact]
    public async Task ReadClientFrame_aceita_comprimento_estendido_de_16_bits()
    {
        byte[] payload = Enumerable.Range(0, 200).Select(i => (byte)i).ToArray();
        using var stream = new MemoryStream(MaskedFrame(0x2, payload));

        var frame = await WebSocketFrames.ReadClientFrameAsync(stream, CancellationToken.None);

        Assert.NotNull(frame);
        Assert.Equal(2, frame.Value.opcode);
        Assert.Equal(payload, frame.Value.payload);
    }

    [Fact]
    public async Task ReadClientFrame_devolve_null_no_fim_do_stream()
    {
        using var stream = new MemoryStream(Array.Empty<byte>());

        var frame = await WebSocketFrames.ReadClientFrameAsync(stream, CancellationToken.None);

        Assert.Null(frame);
    }

    [Fact]
    public async Task ReadClientFrame_lanca_quando_payload_passa_de_64_KB()
    {
        // cabeçalho com comprimento 70000 (0x11170) e máscara; o restante nem chega a ser lido
        using var stream = new MemoryStream(new byte[] { 0x81, 0xFF, 0, 0, 0, 0, 0, 0x01, 0x11, 0x70, 0, 0, 0, 0 });

        await Assert.ThrowsAsync<InvalidDataException>(() => WebSocketFrames.ReadClientFrameAsync(stream, CancellationToken.None));
    }

    /// <summary>Monta um quadro como o navegador envia: FIN, opcode dado, máscara fixa e payload mascarado.</summary>
    private static byte[] MaskedFrame(int opcode, byte[] payload)
    {
        byte[] mask = { 0x37, 0xFA, 0x21, 0x3D };
        var frame = new List<byte> { (byte)(0x80 | opcode) };
        if (payload.Length < 126)
        {
            frame.Add((byte)(0x80 | payload.Length));
        }
        else
        {
            frame.Add(0x80 | 126);
            frame.Add((byte)(payload.Length >> 8));
            frame.Add((byte)payload.Length);
        }
        frame.AddRange(mask);
        for (int i = 0; i < payload.Length; i++) frame.Add((byte)(payload[i] ^ mask[i % 4]));
        return frame.ToArray();
    }
}
