using System.Text.Json;
using ConnectDesktop.Core.Tv;
using Xunit;

namespace ConnectDesktop.Core.Tests;

public sealed class LgTvProtocolTests
{
    [Fact]
    public void BuildRegister_sem_chave_omite_client_key_e_pede_pareamento()
    {
        using var doc = JsonDocument.Parse(LgTvProtocol.BuildRegister(null));
        var root = doc.RootElement;

        Assert.Equal("register", root.GetProperty("type").GetString());
        Assert.Equal("register_0", root.GetProperty("id").GetString());
        var payload = root.GetProperty("payload");
        Assert.Equal("PROMPT", payload.GetProperty("pairingType").GetString());
        Assert.False(payload.GetProperty("forcePairing").GetBoolean());
        Assert.False(payload.TryGetProperty("client-key", out _));

        var manifest = payload.GetProperty("manifest");
        Assert.Equal(1, manifest.GetProperty("manifestVersion").GetInt32());
        Assert.Equal("1.1", manifest.GetProperty("appVersion").GetString());
        var permissions = manifest.GetProperty("permissions").EnumerateArray()
            .Select(p => p.GetString()).ToList();
        Assert.Equal(28, permissions.Count);
        Assert.Contains("CONTROL_MOUSE_AND_KEYBOARD", permissions);
        Assert.Contains("WRITE_NOTIFICATION_TOAST", permissions);
    }

    [Fact]
    public void BuildRegister_pede_permissoes_de_captura_de_tela()
    {
        using var doc = JsonDocument.Parse(LgTvProtocol.BuildRegister(null));
        var permissions = doc.RootElement.GetProperty("payload").GetProperty("manifest").GetProperty("permissions")
            .EnumerateArray().Select(p => p.GetString()).ToList();

        Assert.Contains("CONTROL_TV_SCREEN", permissions);
        Assert.Contains("CAPTURE_TV_SCREEN", permissions);
    }

    [Fact]
    public void BuildRegister_com_chave_envia_client_key_e_vazio_omite()
    {
        using var doc = JsonDocument.Parse(LgTvProtocol.BuildRegister("abc123"));
        Assert.Equal("abc123", doc.RootElement.GetProperty("payload").GetProperty("client-key").GetString());

        using var empty = JsonDocument.Parse(LgTvProtocol.BuildRegister(""));
        Assert.False(empty.RootElement.GetProperty("payload").TryGetProperty("client-key", out _));
    }

    [Fact]
    public void BuildRequest_monta_envelope_com_payload()
    {
        using var doc = JsonDocument.Parse(LgTvProtocol.BuildRequest("req_7", "ssap://audio/setMute", new { mute = true }));
        var root = doc.RootElement;

        Assert.Equal("request", root.GetProperty("type").GetString());
        Assert.Equal("req_7", root.GetProperty("id").GetString());
        Assert.Equal("ssap://audio/setMute", root.GetProperty("uri").GetString());
        Assert.True(root.GetProperty("payload").GetProperty("mute").GetBoolean());
    }

    [Fact]
    public void BuildRequest_payload_null_vira_objeto_vazio()
    {
        using var doc = JsonDocument.Parse(LgTvProtocol.BuildRequest("req_1", "ssap://tv/channelUp", null));
        var payload = doc.RootElement.GetProperty("payload");

        Assert.Equal(JsonValueKind.Object, payload.ValueKind);
        Assert.Empty(payload.EnumerateObject());
    }

    [Fact]
    public void PointerMove_formato_exato()
    {
        Assert.Equal("type:move\ndx:5\ndy:-3\ndown:0\n\n", LgTvProtocol.PointerMove(5, -3));
    }

    [Fact]
    public void PointerClick_formato_exato()
    {
        Assert.Equal("type:click\n\n", LgTvProtocol.PointerClick());
    }

    [Fact]
    public void PointerScroll_inverte_dy()
    {
        Assert.Equal("type:scroll\ndx:0\ndy:-2\n\n", LgTvProtocol.PointerScroll(0, 2));
        Assert.Equal("type:scroll\ndx:1\ndy:3\n\n", LgTvProtocol.PointerScroll(1, -3));
    }

    [Fact]
    public void PointerButton_usa_nome_em_maiusculas()
    {
        Assert.Equal("type:button\nname:ENTER\n\n", LgTvProtocol.PointerButton(TvButton.Enter));
        Assert.Equal("type:button\nname:5\n\n", LgTvProtocol.PointerButton(TvButton.D5));
    }

    [Theory]
    [InlineData(TvButton.D0, "0")]
    [InlineData(TvButton.D9, "9")]
    [InlineData(TvButton.Back, "BACK")]
    [InlineData(TvButton.VolumeUp, "VOLUMEUP")]
    [InlineData(TvButton.FastForward, "FASTFORWARD")]
    public void ButtonName_converte_digitos_e_maiusculas(TvButton button, string expected)
    {
        Assert.Equal(expected, LgTvProtocol.ButtonName(button));
    }

    [Fact]
    public void ParseLaunchPoints_le_id_e_title()
    {
        const string json = """
        {"launchPoints":[
            {"id":"netflix","title":"Netflix","icon":"x.png"},
            {"id":"youtube.leanback.v4","title":"YouTube"},
            {"title":"sem id"}
        ]}
        """;
        using var doc = JsonDocument.Parse(json);

        var apps = LgTvProtocol.ParseLaunchPoints(doc.RootElement);

        Assert.Equal(2, apps.Count);
        Assert.Equal(new TvApp("netflix", "Netflix"), apps[0]);
        Assert.Equal(new TvApp("youtube.leanback.v4", "YouTube"), apps[1]);
    }

    [Fact]
    public void ParseLaunchPoints_sem_lista_devolve_vazio()
    {
        using var doc = JsonDocument.Parse("{}");
        Assert.Empty(LgTvProtocol.ParseLaunchPoints(doc.RootElement));
    }

    [Fact]
    public void RewritePointerUrl_conexao_segura_troca_para_wss_3001()
    {
        Assert.Equal(
            "wss://192.168.0.114:3001/resources/abc?x=1",
            LgTvProtocol.RewritePointerUrl("ws://192.168.0.114:3000/resources/abc?x=1", true, "192.168.0.114"));
    }

    [Fact]
    public void RewritePointerUrl_conexao_simples_mantem_endereco()
    {
        const string original = "ws://192.168.0.114:3000/resources/abc";
        Assert.Equal(original, LgTvProtocol.RewritePointerUrl(original, false, "192.168.0.114"));
    }
}
