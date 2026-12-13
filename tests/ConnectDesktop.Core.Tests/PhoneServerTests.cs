using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using ConnectDesktop.Core.Cast;
using ConnectDesktop.Core.Phone;
using ConnectDesktop.Core.Platform;
using ConnectDesktop.Core.Settings;
using ConnectDesktop.Core.Tv;
using Xunit;

namespace ConnectDesktop.Core.Tests;

public sealed class PhoneServerTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);
    private static readonly byte[] Video = Encoding.ASCII.GetBytes("FAKE-FMP4-PAYLOAD");

    [Fact]
    public async Task Rota_raiz_devolve_200_com_a_pagina()
    {
        var auth = new PhoneAuth(new AppSettings(), () => { });
        await using var server = new PhoneServer(auth, new ServerActions(), _ => new FakeVideo(Video));
        await server.StartAsync(0);

        string response = await RawAsync(server.Port, "GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");

        Assert.StartsWith("HTTP/1.1 200 OK", response, StringComparison.Ordinal);
        Assert.Contains("Connect Desktop", response, StringComparison.Ordinal);
        Assert.Contains("Cache-Control: no-store", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pareamento_com_codigo_certo_devolve_token()
    {
        var auth = new PhoneAuth(new AppSettings(), () => { });
        await using var server = new PhoneServer(auth, new ServerActions(), _ => new FakeVideo(Video));
        await server.StartAsync(0);
        string body = "{\"code\":\"" + auth.CurrentCode + "\",\"name\":\"Galaxy\"}";

        string response = await RawAsync(server.Port, PostRequest("/api/pair", body));

        Assert.StartsWith("HTTP/1.1 200 OK", response, StringComparison.Ordinal);
        using JsonDocument doc = JsonDocument.Parse(BodyOf(response));
        string token = doc.RootElement.GetProperty("token").GetString()!;
        Assert.NotNull(auth.Validate(token));
    }

    [Fact]
    public async Task Pareamento_com_codigo_errado_devolve_401()
    {
        var auth = new PhoneAuth(new AppSettings(), () => { });
        await using var server = new PhoneServer(auth, new ServerActions(), _ => new FakeVideo(Video));
        await server.StartAsync(0);
        string wrong = auth.CurrentCode == "000000" ? "111111" : "000000";
        string body = "{\"code\":\"" + wrong + "\",\"name\":\"Galaxy\"}";

        string response = await RawAsync(server.Port, PostRequest("/api/pair", body));

        Assert.StartsWith("HTTP/1.1 401", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Api_me_com_token_valido_devolve_dados_do_celular()
    {
        var auth = new PhoneAuth(new AppSettings(), () => { });
        await using var server = new PhoneServer(auth, new ServerActions(), _ => new FakeVideo(Video));
        await server.StartAsync(0);
        var paired = auth.TryPair(auth.CurrentCode, "Galaxy", IPAddress.Loopback, out _);

        string response = await RawAsync(server.Port, $"GET /api/me?token={paired!.Value.Token} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");

        Assert.StartsWith("HTTP/1.1 200 OK", response, StringComparison.Ordinal);
        Assert.Contains("\"tv\":false", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ws_ctl_sem_token_e_recusado()
    {
        var auth = new PhoneAuth(new AppSettings(), () => { });
        await using var server = new PhoneServer(auth, new ServerActions(), _ => new FakeVideo(Video));
        await server.StartAsync(0);

        using var ws = new ClientWebSocket();
        await Assert.ThrowsAnyAsync<Exception>(() =>
            ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws/ctl"), CancellationToken.None).WaitAsync(WaitLimit));
    }

    [Fact]
    public async Task Ws_ctl_com_token_recebe_hello_e_executa_move()
    {
        var auth = new PhoneAuth(new AppSettings(), () => { });
        var actions = new ServerActions();
        await using var server = new PhoneServer(auth, actions, _ => new FakeVideo(Video));
        await server.StartAsync(0);
        var paired = auth.TryPair(auth.CurrentCode, "Galaxy", IPAddress.Loopback, out _);

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(
            new Uri($"ws://127.0.0.1:{server.Port}/ws/ctl?token={paired!.Value.Token}"),
            CancellationToken.None).WaitAsync(WaitLimit);

        string hello = await ReceiveTextAsync(ws);
        Assert.Contains("\"t\":\"hello\"", hello, StringComparison.Ordinal);
        Assert.Contains("\"w\":1920", hello, StringComparison.Ordinal);

        await ws.SendAsync(Encoding.UTF8.GetBytes("""{"t":"move","dx":1,"dy":2}"""), WebSocketMessageType.Text, true, CancellationToken.None)
            .WaitAsync(WaitLimit);
        await WaitForAsync(() => actions.Calls.Contains("move 1,2"));
    }

    [Fact]
    public async Task Ws_pc_recebe_os_bytes_da_fonte_em_quadro_binario()
    {
        var auth = new PhoneAuth(new AppSettings(), () => { });
        await using var server = new PhoneServer(auth, new ServerActions(), _ => new FakeVideo(Video));
        await server.StartAsync(0);
        var paired = auth.TryPair(auth.CurrentCode, "Galaxy", IPAddress.Loopback, out _);

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(
            new Uri($"ws://127.0.0.1:{server.Port}/ws/pc?token={paired!.Value.Token}&q=720p60"),
            CancellationToken.None).WaitAsync(WaitLimit);

        var buffer = new byte[1024];
        WebSocketReceiveResult result = await ws.ReceiveAsync(buffer, CancellationToken.None).WaitAsync(WaitLimit);

        Assert.Equal(WebSocketMessageType.Binary, result.MessageType);
        Assert.Equal(Video, buffer[..result.Count]);
    }

    [Fact]
    public async Task Requisicao_incompleta_e_fechada_pelo_tempo_limite()
    {
        var auth = new PhoneAuth(new AppSettings(), () => { });
        await using var server = new PhoneServer(auth, new ServerActions(), _ => new FakeVideo(Video))
        {
            RequestTimeout = TimeSpan.FromSeconds(1)
        };
        await server.StartAsync(0);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port).WaitAsync(WaitLimit);
        using NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\n"));

        // o servidor não recebe o fim do cabeçalho: tem que fechar sozinho (sem resposta)
        using var reply = new MemoryStream();
        await stream.CopyToAsync(reply).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(reply.ToArray());
    }

    [Fact]
    public async Task StopAsync_e_idempotente_e_IsRunning_muda()
    {
        var auth = new PhoneAuth(new AppSettings(), () => { });
        var server = new PhoneServer(auth, new ServerActions(), _ => new FakeVideo(Video));
        await server.StartAsync(0);
        Assert.True(server.IsRunning);

        await server.StopAsync();
        await server.StopAsync();

        Assert.False(server.IsRunning);
        await server.DisposeAsync();
    }

    private static string PostRequest(string path, string body) =>
        $"POST {path} HTTP/1.1\r\n" +
        "Host: localhost\r\n" +
        "Content-Type: application/json\r\n" +
        $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n" +
        "Connection: close\r\n\r\n" +
        body;

    private static string BodyOf(string response)
    {
        int start = response.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return response[(start + 4)..];
    }

    /// <summary>Envia uma requisição HTTP crua e lê a resposta até o servidor fechar.</summary>
    private static async Task<string> RawAsync(int port, string request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(WaitLimit);
        using NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.UTF8.GetBytes(request));

        using var reply = new MemoryStream();
        await stream.CopyToAsync(reply).WaitAsync(WaitLimit);
        return Encoding.UTF8.GetString(reply.ToArray());
    }

    private static async Task<string> ReceiveTextAsync(ClientWebSocket ws)
    {
        var buffer = new byte[4096];
        WebSocketReceiveResult result = await ws.ReceiveAsync(buffer, CancellationToken.None).WaitAsync(WaitLimit);
        return Encoding.UTF8.GetString(buffer, 0, result.Count);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        DateTime limit = DateTime.UtcNow + WaitLimit;
        while (!condition())
        {
            if (DateTime.UtcNow > limit) Assert.Fail("Tempo esgotado esperando a ação chegar.");
            await Task.Delay(20);
        }
    }

    /// <summary>Ações do PC gravadas em fila; sem TV conectada.</summary>
    private sealed class ServerActions : IPhoneActions
    {
        public ConcurrentQueue<string> Calls { get; } = new();
        public ScreenBounds DesktopBounds => new(0, 0, 1920, 1080);
        public ILgTvClient? Tv => null;
        public string? TvName => null;

        public event Action? TvChanged
        {
            add { }
            remove { }
        }

        public void MouseMoveRelative(int dx, int dy) => Calls.Enqueue($"move {dx},{dy}");
        public void MouseMoveNormalized(double x, double y) => Calls.Enqueue("abs");
        public void MouseButton(MouseButton button, bool down) => Calls.Enqueue("btn");
        public void MouseWheel(int dx, int dy) => Calls.Enqueue("wheel");
        public void Key(ushort hid, bool down) => Calls.Enqueue("key");
        public void TypeText(string text) => Calls.Enqueue("text " + text);
    }

    /// <summary>Fonte de vídeo com bytes fixos; termina depois de entregá-los.</summary>
    private sealed class FakeVideo : IVideoSource
    {
        public FakeVideo(byte[] data)
        {
            Output = new MemoryStream(data);
        }

        public Stream Output { get; }
        public string EncoderName => "fake";

        public Task StartAsync(CastPreset preset, CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            Output.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
