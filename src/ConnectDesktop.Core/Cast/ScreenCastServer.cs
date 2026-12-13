using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace ConnectDesktop.Core.Cast;

/// <summary>
/// Servidor HTTP + WebSocket mínimo (TcpListener, sem HttpListener) que entrega a página do player e o fMP4 da fonte.
/// Rotas: "/" (página do player), "/ws" (WebSocket: servidor manda binário, cliente manda texto JSON de CastStats).
/// Um espectador por vez: um novo "/ws" derruba o anterior. Cada "/ws" cria um IVideoSource novo e o descarta ao sair.
/// </summary>
public sealed class ScreenCastServer : IScreenCastServer
{
    private const int MaxRequestBytes = 8192;
    private const int MaxHeaderBytes = 10;
    private const int ChunkBytes = 256 * 1024;

    private static readonly JsonSerializerOptions StatsJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly object _gate = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _listenCts;
    private Viewer? _current;
    private bool _running;
    private bool _hasViewer;
    private int _port;

    public bool IsRunning
    {
        get { lock (_gate) return _running; }
    }

    public int Port
    {
        get { lock (_gate) return _port; }
    }

    public bool HasViewer
    {
        get { lock (_gate) return _hasViewer; }
    }

    public event Action<CastStats>? StatsReceived;
    public event Action<bool>? ViewerChanged;
    public event Action<string>? Error;

    public Task StartAsync(int port, CastPreset preset, Func<IVideoSource> sourceFactory, IPAddress? allowedClient, CancellationToken ct = default)
    {
        TcpListener listener;
        CancellationToken listenToken;
        lock (_gate)
        {
            if (_running) return Task.CompletedTask;

            listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            _listener = listener;
            _port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _listenCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            listenToken = _listenCts.Token;
            _running = true;
        }

        var config = new CastConfig(preset, sourceFactory, allowedClient);
        _ = AcceptLoopAsync(listener, config, listenToken);
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        TcpListener? listener;
        CancellationTokenSource? listenCts;
        Viewer? viewer;
        bool hadViewer;
        lock (_gate)
        {
            listener = _listener;
            listenCts = _listenCts;
            viewer = _current;
            hadViewer = _hasViewer;
            _listener = null;
            _listenCts = null;
            _current = null;
            _hasViewer = false;
            _running = false;
        }

        try
        {
            listenCts?.Cancel();
            listener?.Stop();
        }
        catch (Exception ex)
        {
            Debug.WriteLine("ScreenCastServer stop: " + ex.Message);
        }

        viewer?.Cts.Cancel();
        if (hadViewer) Notify(ViewerChanged, false);
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CastConfig config, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(ct);
                client.NoDelay = true;
                _ = Task.Run(() => HandleConnectionAsync(client, config));
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("ScreenCastServer accept: " + ex.Message);
        }
    }

    private async Task HandleConnectionAsync(TcpClient client, CastConfig config)
    {
        using (client)
        {
            try
            {
                if (!IsAllowed(client, config.AllowedClient))
                {
                    Debug.WriteLine("ScreenCastServer: conexão recusada de " + client.Client.RemoteEndPoint);
                    return;
                }

                NetworkStream stream = client.GetStream();
                string? request = await ReadRequestAsync(stream);
                if (request == null) return;

                string target = RequestTarget(request);
                string? key = GetHeader(request, "Sec-WebSocket-Key");
                bool upgrade = string.Equals(GetHeader(request, "Upgrade"), "websocket", StringComparison.OrdinalIgnoreCase);

                if (target == "/")
                {
                    byte[] html = Encoding.UTF8.GetBytes(CastPlayerPage.Html(config.Preset));
                    await WriteHttpAsync(stream, "200 OK", "text/html; charset=utf-8", html);
                }
                else if (target == "/ws" && upgrade)
                {
                    if (key == null)
                    {
                        await WriteHttpAsync(stream, "400 Bad Request", "text/plain; charset=utf-8", Array.Empty<byte>());
                        return;
                    }

                    string accept = WebSocketFrames.AcceptKey(key);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        "HTTP/1.1 101 Switching Protocols\r\n" +
                        "Upgrade: websocket\r\n" +
                        "Connection: Upgrade\r\n" +
                        $"Sec-WebSocket-Accept: {accept}\r\n\r\n"));
                    await ServeViewerAsync(stream, config);
                }
                else
                {
                    await WriteHttpAsync(stream, "404 Not Found", "text/plain; charset=utf-8", Array.Empty<byte>());
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("ScreenCastServer conexão: " + ex.GetType().Name + " " + ex.Message);
            }
        }
    }

    /// <summary>Atende um espectador: cria a fonte, copia o vídeo para o socket e lê as estatísticas do cliente.</summary>
    private async Task ServeViewerAsync(NetworkStream stream, CastConfig config)
    {
        var viewer = new Viewer();
        IVideoSource? source = null;
        try
        {
            ReplaceViewer(viewer);
            try
            {
                source = config.SourceFactory();
                await source.StartAsync(config.Preset, viewer.Cts.Token);
            }
            catch (CastUnavailableException ex)
            {
                Notify(Error, ex.Message);
                await stream.WriteAsync(WebSocketFrames.CloseFrame());
                return;
            }

            if (!MarkStreaming(viewer)) return;
            Notify(ViewerChanged, true);

            Task copy = CopyOutputAsync(source.Output, stream, viewer.Cts.Token);
            Task read = ReadClientAsync(stream, viewer.Cts.Token);
            await Task.WhenAny(copy, read);
            viewer.Cts.Cancel();
            await DisposeSourceAsync(source);
            source = null;
            await Task.WhenAll(copy, read);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("ScreenCastServer espectador: " + ex.GetType().Name + " " + ex.Message);
        }
        finally
        {
            viewer.Cts.Cancel();
            await DisposeSourceAsync(source);
            if (EndViewer(viewer)) Notify(ViewerChanged, false);
        }
    }

    /// <summary>Copia o fMP4 da fonte para o socket, um quadro binário por leitura, com um único WriteAsync.</summary>
    private static async Task CopyOutputAsync(Stream output, NetworkStream stream, CancellationToken ct)
    {
        byte[] frame = new byte[MaxHeaderBytes + ChunkBytes];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int r = await output.ReadAsync(frame.AsMemory(MaxHeaderBytes, ChunkBytes), ct);
                if (r <= 0) break;

                byte[] header = WebSocketFrames.BinaryHeader(r);
                int offset = MaxHeaderBytes - header.Length;
                header.CopyTo(frame, offset);
                await stream.WriteAsync(frame.AsMemory(offset, header.Length + r), ct);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("ScreenCastServer envio: " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>Lê quadros do cliente: texto JSON de CastStats; close encerra.</summary>
    private async Task ReadClientAsync(NetworkStream stream, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var frame = await WebSocketFrames.ReadClientFrameAsync(stream, ct);
                if (frame == null) break;

                (int opcode, byte[] payload) = frame.Value;
                if (opcode == 0x8) break;
                if (opcode == 0x1) ReadStats(payload);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("ScreenCastServer leitura: " + ex.GetType().Name + " " + ex.Message);
        }
    }

    private void ReadStats(byte[] payload)
    {
        try
        {
            CastStats? stats = JsonSerializer.Deserialize<CastStats>(Encoding.UTF8.GetString(payload), StatsJsonOptions);
            if (stats != null) Notify(StatsReceived, stats);
        }
        catch (JsonException ex)
        {
            Debug.WriteLine("ScreenCastServer stats inválidas: " + ex.Message);
        }
    }

    /// <summary>Registra o espectador novo e derruba o anterior.</summary>
    private void ReplaceViewer(Viewer viewer)
    {
        Viewer? previous;
        bool hadViewer;
        lock (_gate)
        {
            previous = _current;
            hadViewer = _hasViewer;
            _current = viewer;
            _hasViewer = false;
        }

        previous?.Cts.Cancel();
        if (hadViewer) Notify(ViewerChanged, false);
    }

    /// <summary>Marca o espectador como transmitindo; falso se ele já foi substituído.</summary>
    private bool MarkStreaming(Viewer viewer)
    {
        lock (_gate)
        {
            if (_current != viewer) return false;
            _hasViewer = true;
            return true;
        }
    }

    /// <summary>Remove o espectador se ele ainda for o atual. Devolve true se estava transmitindo.</summary>
    private bool EndViewer(Viewer viewer)
    {
        lock (_gate)
        {
            if (_current != viewer) return false;
            _current = null;
            bool had = _hasViewer;
            _hasViewer = false;
            return had;
        }
    }

    private static bool IsAllowed(TcpClient client, IPAddress? allowed)
    {
        if (allowed == null) return true;
        if (client.Client.RemoteEndPoint is not IPEndPoint remote) return false;
        return remote.Address.MapToIPv4().Equals(allowed.MapToIPv4());
    }

    private static async Task<string?> ReadRequestAsync(NetworkStream stream)
    {
        var builder = new StringBuilder();
        byte[] chunk = new byte[1024];
        while (builder.Length < MaxRequestBytes)
        {
            int n = await stream.ReadAsync(chunk);
            if (n <= 0) return null;

            builder.Append(Encoding.ASCII.GetString(chunk, 0, n));
            string text = builder.ToString();
            if (text.Contains("\r\n\r\n", StringComparison.Ordinal)) return text;
        }
        return null;
    }

    private static string RequestTarget(string request)
    {
        string[] parts = request.Split("\r\n")[0].Split(' ');
        if (parts.Length < 2) return string.Empty;
        return parts[1].Split('?')[0];
    }

    private static string? GetHeader(string request, string name)
    {
        foreach (string line in request.Split("\r\n"))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            if (string.Equals(line[..colon].Trim(), name, StringComparison.OrdinalIgnoreCase))
                return line[(colon + 1)..].Trim();
        }
        return null;
    }

    private static async Task WriteHttpAsync(NetworkStream stream, string status, string contentType, byte[] body)
    {
        byte[] head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head);
        if (body.Length > 0) await stream.WriteAsync(body);
    }

    private static async Task DisposeSourceAsync(IVideoSource? source)
    {
        if (source == null) return;
        try
        {
            await source.DisposeAsync();
        }
        catch (Exception ex)
        {
            Debug.WriteLine("ScreenCastServer fonte: " + ex.Message);
        }
    }

    private static void Notify<T>(Action<T>? handler, T value)
    {
        try
        {
            handler?.Invoke(value);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("ScreenCastServer evento: " + ex.Message);
        }
    }

    private sealed class Viewer
    {
        public CancellationTokenSource Cts { get; } = new();
    }

    private sealed record CastConfig(CastPreset Preset, Func<IVideoSource> SourceFactory, IPAddress? AllowedClient);
}
