using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using ConnectDesktop.Core.Cast;
using Xunit;

namespace ConnectDesktop.Core.Tests;

public sealed class ScreenCastServerTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);
    private static readonly byte[] Video = Encoding.ASCII.GetBytes("FAKE-FMP4-PAYLOAD");

    [Fact]
    public async Task Rota_raiz_devolve_pagina_do_player()
    {
        await using var server = new ScreenCastServer();
        await server.StartAsync(0, CastPreset.P1080p60, () => new FakeSource(Video), null);

        string response = await HttpGetAsync(server.Port, "/");

        Assert.StartsWith("HTTP/1.1 200 OK", response, StringComparison.Ordinal);
        Assert.Contains("MediaSource", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rota_desconhecida_devolve_404()
    {
        await using var server = new ScreenCastServer();
        await server.StartAsync(0, CastPreset.P1080p60, () => new FakeSource(Video), null);

        string response = await HttpGetAsync(server.Port, "/nada");

        Assert.StartsWith("HTTP/1.1 404", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ws_envia_os_bytes_da_fonte_em_quadro_binario()
    {
        await using var server = new ScreenCastServer();
        await server.StartAsync(0, CastPreset.P720p60, () => new FakeSource(Video), null);

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), CancellationToken.None).WaitAsync(WaitLimit);
        var buffer = new byte[1024];
        WebSocketReceiveResult result = await ws.ReceiveAsync(buffer, CancellationToken.None).WaitAsync(WaitLimit);

        Assert.Equal(WebSocketMessageType.Binary, result.MessageType);
        Assert.Equal(Video, buffer[..result.Count]);
    }

    [Fact]
    public async Task Stats_do_cliente_disparam_StatsReceived()
    {
        await using var server = new ScreenCastServer();
        await server.StartAsync(0, CastPreset.P720p60, () => new FakeSource(Video), null);
        var received = new TaskCompletionSource<CastStats>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.StatsReceived += stats => received.TrySetResult(stats);

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), CancellationToken.None).WaitAsync(WaitLimit);
        const string json = "{\"fps\":59.5,\"bufferMs\":120,\"dropped\":3,\"stalls\":1,\"width\":1280,\"height\":720}";
        await ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None).WaitAsync(WaitLimit);

        CastStats stats = await received.Task.WaitAsync(WaitLimit);
        Assert.Equal(new CastStats(59.5, 120, 3, 1, 1280, 720), stats);
    }

    [Fact]
    public async Task IP_fora_da_lista_permitida_e_recusado()
    {
        await using var server = new ScreenCastServer();
        await server.StartAsync(0, CastPreset.P1080p60, () => new FakeSource(Video), IPAddress.Parse("10.9.9.9"));

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
        using NetworkStream stream = tcp.GetStream();
        byte[] buffer = new byte[256];
        int n = await stream.ReadAsync(buffer).AsTask().WaitAsync(WaitLimit);

        Assert.Equal(0, n);
    }

    private static async Task<string> HttpGetAsync(int port, string path)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        using NetworkStream stream = tcp.GetStream();
        byte[] request = Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(request);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync().WaitAsync(WaitLimit);
    }

    /// <summary>Fonte fake: entrega os bytes dados e mantém o fluxo aberto até ser descartada.</summary>
    private sealed class FakeSource : IVideoSource
    {
        public FakeSource(byte[] data)
        {
            Output = new HoldingStream(data);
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

    /// <summary>Stream de leitura: devolve os bytes dados e depois espera até ser descartado (Read = 0).</summary>
    private sealed class HoldingStream : Stream
    {
        private readonly byte[] _data;
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _pos;

        public HoldingStream(byte[] data)
        {
            _data = data;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos < _data.Length)
            {
                int n = Math.Min(buffer.Length, _data.Length - _pos);
                _data.AsMemory(_pos, n).CopyTo(buffer);
                _pos += n;
                return n;
            }

            await _closed.Task.WaitAsync(cancellationToken);
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _closed.TrySetResult();
            base.Dispose(disposing);
        }
    }
}
