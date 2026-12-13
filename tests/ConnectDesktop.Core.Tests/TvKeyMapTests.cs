using ConnectDesktop.Core.Tv;
using Xunit;

namespace ConnectDesktop.Core.Tests;

public sealed class TvKeyMapTests
{
    [Theory]
    [InlineData((ushort)0x52, TvButton.Up)]
    [InlineData((ushort)0x51, TvButton.Down)]
    [InlineData((ushort)0x50, TvButton.Left)]
    [InlineData((ushort)0x4F, TvButton.Right)]
    [InlineData((ushort)0x28, TvButton.Enter)]
    [InlineData((ushort)0x58, TvButton.Enter)]
    [InlineData((ushort)0x29, TvButton.Back)]
    [InlineData((ushort)0x4A, TvButton.Home)]
    public void Teclas_de_controle_viram_botao(ushort hid, TvButton button)
    {
        TvKeyAction? action = TvKeyMap.Map(hid, false);

        Assert.Equal(new TvKeyAction(button, null, 0), action);
    }

    [Fact]
    public void Backspace_apaga_um_caractere()
    {
        TvKeyAction? action = TvKeyMap.Map(0x2A, false);

        Assert.Equal(new TvKeyAction(null, null, 1), action);
    }

    [Fact]
    public void Espaco_vira_texto_espaco()
    {
        TvKeyAction? action = TvKeyMap.Map(0x2C, false);

        Assert.Equal(new TvKeyAction(null, " ", 0), action);
    }

    [Fact]
    public void Letra_sem_shift_vira_minuscula()
    {
        TvKeyAction? action = TvKeyMap.Map(0x04, false);

        Assert.Equal(new TvKeyAction(null, "a", 0), action);
    }

    [Fact]
    public void Letra_com_shift_vira_maiuscula()
    {
        TvKeyAction? action = TvKeyMap.Map(0x04, true);

        Assert.Equal(new TvKeyAction(null, "A", 0), action);
    }

    [Fact]
    public void Digitos_seguem_a_ordem_1_a_0()
    {
        Assert.Equal("1", TvKeyMap.Map(0x1E, false)?.Text);
        Assert.Equal("9", TvKeyMap.Map(0x26, false)?.Text);
        Assert.Equal("0", TvKeyMap.Map(0x27, false)?.Text);
    }

    [Fact]
    public void Digitos_com_shift_viram_simbolos_US()
    {
        Assert.Equal("!", TvKeyMap.Map(0x1E, true)?.Text);
        Assert.Equal("%", TvKeyMap.Map(0x22, true)?.Text);
        Assert.Equal(")", TvKeyMap.Map(0x27, true)?.Text);
    }

    [Theory]
    [InlineData((ushort)0x2D, false, "-")]
    [InlineData((ushort)0x2D, true, "_")]
    [InlineData((ushort)0x33, false, ";")]
    [InlineData((ushort)0x33, true, ":")]
    [InlineData((ushort)0x34, false, "'")]
    [InlineData((ushort)0x34, true, "\"")]
    [InlineData((ushort)0x37, false, ".")]
    [InlineData((ushort)0x38, true, "?")]
    public void Pontuacao_US_com_e_sem_shift(ushort hid, bool shift, string expected)
    {
        Assert.Equal(new TvKeyAction(null, expected, 0), TvKeyMap.Map(hid, shift));
    }

    [Theory]
    [InlineData((ushort)0x2B)] // Tab
    [InlineData((ushort)0xE0)] // LeftCtrl
    [InlineData((ushort)0xE1)] // LeftShift
    [InlineData((ushort)0xE2)] // LeftAlt
    [InlineData((ushort)0x3A)] // F1
    public void Tab_modificadores_e_resto_sao_nulos(ushort hid)
    {
        Assert.Null(TvKeyMap.Map(hid, false));
    }
}
