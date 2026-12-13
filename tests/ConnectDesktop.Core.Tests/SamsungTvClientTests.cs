using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using ConnectDesktop.Core.Tv;
using ConnectDesktop.Core.Tv.Samsung;
using Xunit;

namespace ConnectDesktop.Core.Tests;

/// <summary>Funções puras do protocolo samsung.remote.control (sem rede).</summary>
public sealed class SamsungProtocolTests
{
    [Fact]
    public void BuildKey_monta_click_com_SendRemoteKey()
    {
        using var doc = JsonDocument.Parse(SamsungProtocol.BuildKey("KEY_UP"));
        var root = doc.RootElement;

        Assert.Equal("ms.remote.control", root.GetProperty("method").GetString());
        var p = root.GetProperty("params");
        Assert.Equal("Click", p.GetProperty("Cmd").GetString());
        Assert.Equal("KEY_UP", p.GetProperty("DataOfCmd").GetString());
        Assert.Equal("false", p.GetProperty("Option").GetString());
        Assert.Equal("SendRemoteKey", p.GetProperty("TypeOfRemote").GetString());
    }

    [Fact]
    public void KeyFor_mapeia_todos_os_botoes()
    {
        var expected = new Dictionary<TvButton, string>
        {
            [TvButton.Up] = "KEY_UP",
            [TvButton.Down] = "KEY_DOWN",
            [TvButton.Left] = "KEY_LEFT",
            [TvButton.Right] = "KEY_RIGHT",
            [TvButton.Enter] = "KEY_ENTER",
            [TvButton.Back] = "KEY_RETURN",
            [TvButton.Home] = "KEY_HOME",
            [TvButton.Exit] = "KEY_EXIT",
            [TvButton.Menu] = "KEY_MENU",
            [TvButton.Info] = "KEY_INFO",
            [TvButton.VolumeUp] = "KEY_VOLUP",
            [TvButton.VolumeDown] = "KEY_VOLDOWN",
            [TvButton.Mute] = "KEY_MUTE",
            [TvButton.ChannelUp] = "KEY_CHUP",
            [TvButton.ChannelDown] = "KEY_CHDOWN",
            [TvButton.Play] = "KEY_PLAY",
            [TvButton.Pause] = "KEY_PAUSE",
            [TvButton.Stop] = "KEY_STOP",
            [TvButton.Rewind] = "KEY_REWIND",
            [TvButton.FastForward] = "KEY_FF",
            [TvButton.Red] = "KEY_RED",
            [TvButton.Green] = "KEY_GREEN",
            [TvButton.Yellow] = "KEY_YELLOW",
            [TvButton.Blue] = "KEY_CYAN",
            [TvButton.D0] = "KEY_0",
            [TvButton.D1] = "KEY_1",
            [TvButton.D2] = "KEY_2",
            [TvButton.D3] = "KEY_3",
            [TvButton.D4] = "KEY_4",
            [TvButton.D5] = "KEY_5",
            [TvButton.D6] = "KEY_6",
            [TvButton.D7] = "KEY_7",
            [TvButton.D8] = "KEY_8",
            [TvButton.D9] = "KEY_9",
        };

        Assert.Equal(Enum.GetValues<TvButton>().Length, expected.Count);
        foreach (var (button, key) in expected)
            Assert.Equal(key, SamsungProtocol.KeyFor(button));
    }

    [Fact]
    public void BuildMove_envia_posicao_relativa_e_tempo()
    {
        using var doc = JsonDocument.Parse(SamsungProtocol.BuildMove(5, -3, 1700000000123L));
        var p = doc.RootElement.GetProperty("params");

        Assert.Equal("Move", p.GetProperty("Cmd").GetString());
        Assert.Equal("ProcessMouseDevice", p.GetProperty("TypeOfRemote").GetString());
        var position = p.GetProperty("Position");
        Assert.Equal(5, position.GetProperty("x").GetInt32());
        Assert.Equal(-3, position.GetProperty("y").GetInt32());
        Assert.Equal("1700000000123", position.GetProperty("Time").GetString());
    }

    [Fact]
    public void BuildClick_envia_clique_esquerdo()
    {
        using var doc = JsonDocument.Parse(SamsungProtocol.BuildClick());
        var p = doc.RootElement.GetProperty("params");

        Assert.Equal("LeftClick", p.GetProperty("Cmd").GetString());
        Assert.Equal("ProcessMouseDevice", p.GetProperty("TypeOfRemote").GetString());
    }

    [Fact]
    public void BuildText_envia_texto_em_base64_utf8()
    {
        using var doc = JsonDocument.Parse(SamsungProtocol.BuildText("olá"));
        var p = doc.RootElement.GetProperty("params");

        Assert.Equal("b2zDoQ==", p.GetProperty("Cmd").GetString());
        Assert.Equal("base64", p.GetProperty("DataOfCmd").GetString());
        Assert.Equal("SendInputString", p.GetProperty("TypeOfRemote").GetString());
    }

    [Fact]
    public void BuildEnter_envia_SendInputEnd()
    {
        using var doc = JsonDocument.Parse(SamsungProtocol.BuildEnter());
        var p = doc.RootElement.GetProperty("params");

        Assert.Equal("", p.GetProperty("Cmd").GetString());
        Assert.Equal("SendInputEnd", p.GetProperty("TypeOfRemote").GetString());
    }

    [Fact]
    public void BuildLaunchApp_usa_NATIVE_LAUNCH_quando_id_tem_ponto()
    {
        using var native = JsonDocument.Parse(SamsungProtocol.BuildLaunchApp("org.tizen.youtube"));
        var emit = native.RootElement;
        Assert.Equal("ms.channel.emit", emit.GetProperty("method").GetString());
        var p = emit.GetProperty("params");
        Assert.Equal("ed.apps.launch", p.GetProperty("event").GetString());
        Assert.Equal("host", p.GetProperty("to").GetString());
        Assert.Equal("org.tizen.youtube", p.GetProperty("data").GetProperty("appId").GetString());
        Assert.Equal("NATIVE_LAUNCH", p.GetProperty("data").GetProperty("action_type").GetString());

        using var deep = JsonDocument.Parse(SamsungProtocol.BuildLaunchApp("111299001912"));
        Assert.Equal("DEEP_LINK", deep.RootElement.GetProperty("params").GetProperty("data").GetProperty("action_type").GetString());
    }

    [Fact]
    public void BuildOpenUrl_leva_a_url_no_metaTag_do_navegador()
    {
        const string url = "https://example.com/video?a=1";
        using var doc = JsonDocument.Parse(SamsungProtocol.BuildOpenUrl(url));
        var p = doc.RootElement.GetProperty("params");

        Assert.Equal("ed.apps.launch", p.GetProperty("event").GetString());
        var data = p.GetProperty("data");
        Assert.Equal("org.tizen.browser", data.GetProperty("appId").GetString());
        Assert.Equal("NATIVE_LAUNCH", data.GetProperty("action_type").GetString());
        Assert.Equal(url, data.GetProperty("metaTag").GetString());
    }

    [Fact]
    public void BuildListApps_pede_ed_installedApp_get()
    {
        using var doc = JsonDocument.Parse(SamsungProtocol.BuildListApps());
        var p = doc.RootElement.GetProperty("params");

        Assert.Equal("ms.channel.emit", doc.RootElement.GetProperty("method").GetString());
        Assert.Equal("ed.installedApp.get", p.GetProperty("event").GetString());
        Assert.Equal("host", p.GetProperty("to").GetString());
    }

    [Fact]
    public void ChannelUri_tem_nome_em_base64_e_token_quando_houver()
    {
        var withToken = SamsungProtocol.ChannelUri("wss", "192.168.0.10", 8002, "12345678");
        Assert.Equal("wss", withToken.Scheme);
        Assert.Equal(8002, withToken.Port);
        Assert.Equal("/api/v2/channels/samsung.remote.control", withToken.AbsolutePath);
        Assert.Contains("name=Q29ubmVjdCBEZXNrdG9w", withToken.Query);
        Assert.Contains("&token=12345678", withToken.Query);

        var withoutToken = SamsungProtocol.ChannelUri("ws", "192.168.0.10", 8001, null);
        Assert.Equal(8001, withoutToken.Port);
        Assert.DoesNotContain("token", withoutToken.Query);
    }
}

/// <summary>Cliente contra um servidor WebSocket falso local (HttpListener em 127.0.0.1).</summary>
public sealed class SamsungTvClientTests
{
    private const string TokenMessage = "{\"event\":\"ms.channel.connect\",\"data\":{\"token\":\"12345678\",\"id\":\"abc\"}}";
    private const string UnauthorizedMessage = "{\"event\":\"ms.channel.unauthorized\"}";

    private static readonly TvInfo Tv = new("127.0.0.1", "TV de teste", TvBrand.SamsungTizen);

    /// <summary>Servidor falso: aceita WebSocket em http://127.0.0.1:porta/ e grava as mensagens recebidas.</summary>
    private sealed class FakeSamsungTv : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Func<WebSocket, Task> _onConnected;

        public FakeSamsungTv(Func<WebSocket, Task> onConnected)
        {
            _onConnected = onConnected;
            Port = FreePort();
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            _ = AcceptLoopAsync();
        }

        public int Port { get; }
        public Channel<string> Received { get; } = Channel.CreateUnbounded<string>();

        public ValueTask DisposeAsync()
        {
            _listener.Close();
            return ValueTask.CompletedTask;
        }

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private async Task AcceptLoopAsync()
        {
            while (true)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }

                if (!context.Request.IsWebSocketRequest)
                {
                    context.Response.StatusCode = 400;
                    context.Response.Close();
                    continue;
                }

                var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
                _ = HandleAsync(socket);
            }
        }

        private async Task HandleAsync(WebSocket ws)
        {
            try
            {
                await _onConnected(ws);
                while (true)
                {
                    var text = await ReceiveTextAsync(ws);
                    if (text == null)
                        break;
                    Received.Writer.TryWrite(text);
                }
            }
            catch (Exception)
            {
                // Cliente encerrou a conexão: nada a fazer no teste.
            }
        }

        private static async Task<string?> ReceiveTextAsync(WebSocket ws)
        {
            var buffer = new byte[8192];
            using var ms = new MemoryStream();
            while (true)
            {
                var result = await ws.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close)
                    return null;
                ms.Write(buffer, 0, result.Count);
                if (result.EndOfMessage)
                    break;
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }
    }

    private static Task SendAsync(WebSocket ws, string text) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    private static SamsungTvClient CreateClient(FakeSamsungTv fake) =>
        new((_, token) => new[] { SamsungProtocol.ChannelUri("ws", "127.0.0.1", fake.Port, token) });

    private static async Task<string> NextMessageAsync(FakeSamsungTv fake)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await fake.Received.Reader.ReadAsync(cts.Token);
    }

    [Fact]
    public async Task ConnectAsync_recebe_token_e_devolve_a_credencial()
    {
        await using var fake = new FakeSamsungTv(ws => SendAsync(ws, TokenMessage));
        await using var client = CreateClient(fake);

        var key = await client.ConnectAsync(Tv, "chave-antiga");

        Assert.Equal("12345678", key);
        Assert.Equal(TvConnectionState.Connected, client.State);
        Assert.Equal(Tv, client.Tv);
    }

    [Fact]
    public async Task ConnectAsync_sem_credencial_passa_por_WaitingForPairing()
    {
        await using var fake = new FakeSamsungTv(ws => SendAsync(ws, TokenMessage));
        await using var client = CreateClient(fake);
        var states = new List<TvConnectionState>();
        client.StateChanged += states.Add;

        var key = await client.ConnectAsync(Tv, null);

        Assert.Equal("12345678", key);
        Assert.Contains(TvConnectionState.WaitingForPairing, states);
        Assert.Equal(TvConnectionState.Connected, states[^1]);
    }

    [Fact]
    public async Task Button_Up_chega_na_TV_como_KEY_UP()
    {
        await using var fake = new FakeSamsungTv(ws => SendAsync(ws, TokenMessage));
        await using var client = CreateClient(fake);
        await client.ConnectAsync(Tv, "chave");

        client.Button(TvButton.Up);
        var message = await NextMessageAsync(fake);

        using var doc = JsonDocument.Parse(message);
        Assert.Equal("ms.remote.control", doc.RootElement.GetProperty("method").GetString());
        var p = doc.RootElement.GetProperty("params");
        Assert.Equal("Click", p.GetProperty("Cmd").GetString());
        Assert.Equal("KEY_UP", p.GetProperty("DataOfCmd").GetString());
        Assert.Equal("SendRemoteKey", p.GetProperty("TypeOfRemote").GetString());
    }

    [Fact]
    public async Task Button_com_valor_fora_do_enum_nao_lanca_e_e_ignorado()
    {
        await using var fake = new FakeSamsungTv(ws => SendAsync(ws, TokenMessage));
        await using var client = CreateClient(fake);
        await client.ConnectAsync(Tv, "chave");

        var invalid = (TvButton)999;
        client.Button(invalid);
        client.Button(TvButton.Down);

        // A primeira mensagem recebida tem de ser a da tecla válida: o botão inválido não envia nada.
        var message = await NextMessageAsync(fake);
        using var doc = JsonDocument.Parse(message);
        Assert.Equal("KEY_DOWN", doc.RootElement.GetProperty("params").GetProperty("DataOfCmd").GetString());
    }

    [Fact]
    public async Task ConnectAsync_recusado_lanca_InvalidOperationException()
    {
        await using var fake = new FakeSamsungTv(ws => SendAsync(ws, UnauthorizedMessage));
        await using var client = CreateClient(fake);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync(Tv, null));

        Assert.Equal("A TV recusou a conexão", ex.Message);
        Assert.Equal(TvConnectionState.Disconnected, client.State);
    }
}
