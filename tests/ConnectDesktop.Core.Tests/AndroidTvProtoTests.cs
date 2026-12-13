using ConnectDesktop.Core.Tv;
using ConnectDesktop.Core.Tv.AndroidTv;
using Xunit;

namespace ConnectDesktop.Core.Tests;

public sealed class AndroidTvProtoTests
{
    [Fact]
    public void Varint_codifica_como_no_protobuf()
    {
        using var ms = new MemoryStream();
        AndroidTvProto.WriteVarint(ms, 300);
        Assert.Equal(new byte[] { 0xAC, 0x02 }, ms.ToArray());

        int pos = 0;
        Assert.Equal(300UL, AndroidTvProto.ReadVarint(new byte[] { 0xAC, 0x02 }, ref pos));
        Assert.Equal(2, pos);
    }

    [Fact]
    public void Int32_negativo_ocupa_10_bytes_e_volta_igual()
    {
        var bytes = new ProtoWriter().WriteInt32(1, -1).ToArray();

        Assert.Equal(11, bytes.Length); // 1 byte de tag + 10 bytes de varint
        Assert.Equal(-1, ProtoMessage.Parse(bytes).Int32(1));
    }

    [Fact]
    public void Mensagem_aninhada_com_todos_os_tipos_faz_ida_e_volta()
    {
        var inner = new ProtoWriter().WriteString(1, "atvremote").WriteInt32(2, 6);
        var outer = new ProtoWriter()
            .WriteInt32(1, 2)
            .WriteInt32(2, 200)
            .WriteBool(3, true)
            .WriteBytes(4, new byte[] { 9, 8, 7 })
            .WriteMessage(10, inner)
            .ToArray();

        var msg = ProtoMessage.Parse(outer);

        Assert.Equal(2, msg.Int32(1));
        Assert.Equal(200, msg.Int32(2));
        Assert.True(msg.Bool(3));
        Assert.Equal(new byte[] { 9, 8, 7 }, msg.Bytes(4));
        var nested = msg.Message(10);
        Assert.NotNull(nested);
        Assert.Equal("atvremote", nested!.String(1));
        Assert.Equal(6, nested.Int32(2));
        Assert.Null(msg.Message(99));
        Assert.Null(msg.Int32(99));
    }

    [Fact]
    public void Campos_repetidos_aparecem_todos()
    {
        var bytes = new ProtoWriter().WriteInt32(5, 1).WriteInt32(5, 2).WriteString(6, "x").ToArray();

        var msg = ProtoMessage.Parse(bytes);

        Assert.Equal(2, msg.All(5).Count());
        Assert.Equal(1, msg.Int32(5));
    }

    [Fact]
    public void Campos_fixed_sao_ignorados_sem_erro()
    {
        // tag campo 7 wire type 5 (fixed32) seguido de 4 bytes, depois campo 1 = 42
        var bytes = new byte[] { 0x3D, 1, 2, 3, 4, 0x08, 42 };

        Assert.Equal(42, ProtoMessage.Parse(bytes).Int32(1));
    }

    [Fact]
    public void Mensagem_truncada_lanca_erro()
    {
        Assert.Throws<InvalidDataException>(() => ProtoMessage.Parse(new byte[] { 0x0A, 0x05, 0x01 }));
    }

    [Fact]
    public void Prefixo_de_tamanho_pequeno_e_lido_de_volta()
    {
        var payload = new byte[] { 1, 2, 3 };
        var framed = AndroidTvProto.WithLengthPrefix(payload);

        Assert.Equal(new byte[] { 3, 1, 2, 3 }, framed);
    }

    [Fact]
    public async Task Prefixo_de_tamanho_grande_usa_varint_de_duas_posicoes()
    {
        var payload = new byte[300];
        for (int i = 0; i < payload.Length; i++)
            payload[i] = (byte)i;
        var framed = AndroidTvProto.WithLengthPrefix(payload);

        Assert.Equal(0xAC, framed[0]);
        Assert.Equal(0x02, framed[1]);
        using var ms = new MemoryStream(framed);
        Assert.Equal(payload, await AndroidTvProto.ReadLengthPrefixedAsync(ms, CancellationToken.None));
    }

    [Fact]
    public void Todo_botao_tem_codigo_de_tecla()
    {
        foreach (var button in Enum.GetValues<TvButton>())
            Assert.NotNull(AndroidTvKeys.KeyCodeOf(button));
    }

    [Fact]
    public void Codigos_dos_botoes_seguem_keycode_android()
    {
        Assert.Equal(19, AndroidTvKeys.KeyCodeOf(TvButton.Up));
        Assert.Equal(20, AndroidTvKeys.KeyCodeOf(TvButton.Down));
        Assert.Equal(21, AndroidTvKeys.KeyCodeOf(TvButton.Left));
        Assert.Equal(22, AndroidTvKeys.KeyCodeOf(TvButton.Right));
        Assert.Equal(23, AndroidTvKeys.KeyCodeOf(TvButton.Enter));
        Assert.Equal(4, AndroidTvKeys.KeyCodeOf(TvButton.Back));
        Assert.Equal(3, AndroidTvKeys.KeyCodeOf(TvButton.Home));
        Assert.Equal(82, AndroidTvKeys.KeyCodeOf(TvButton.Menu));
        Assert.Equal(24, AndroidTvKeys.KeyCodeOf(TvButton.VolumeUp));
        Assert.Equal(166, AndroidTvKeys.KeyCodeOf(TvButton.ChannelUp));
        Assert.Equal(183, AndroidTvKeys.KeyCodeOf(TvButton.Red));
        Assert.Equal(7, AndroidTvKeys.KeyCodeOf(TvButton.D0));
        Assert.Equal(16, AndroidTvKeys.KeyCodeOf(TvButton.D9));
    }

    [Fact]
    public void Letra_minuscula_nao_usa_shift()
    {
        Assert.True(AndroidTvKeys.TryKeyCodeForChar('a', out int code, out bool shift));
        Assert.Equal(29, code);
        Assert.False(shift);
    }

    [Fact]
    public void Letra_maiuscula_pede_shift()
    {
        Assert.True(AndroidTvKeys.TryKeyCodeForChar('A', out int first, out bool shiftA));
        Assert.Equal(29, first);
        Assert.True(shiftA);

        Assert.True(AndroidTvKeys.TryKeyCodeForChar('Z', out int last, out bool shiftZ));
        Assert.Equal(54, last);
        Assert.True(shiftZ);
    }

    [Fact]
    public void Digito_e_espaco_viram_tecla()
    {
        Assert.True(AndroidTvKeys.TryKeyCodeForChar('5', out int digit, out bool shiftDigit));
        Assert.Equal(12, digit);
        Assert.False(shiftDigit);

        Assert.True(AndroidTvKeys.TryKeyCodeForChar(' ', out int space, out _));
        Assert.Equal(62, space);
    }

    [Fact]
    public void Caractere_sem_tecla_retorna_falso()
    {
        Assert.False(AndroidTvKeys.TryKeyCodeForChar('!', out _, out _));
        Assert.False(AndroidTvKeys.TryKeyCodeForChar('é', out _, out _));
    }
}
