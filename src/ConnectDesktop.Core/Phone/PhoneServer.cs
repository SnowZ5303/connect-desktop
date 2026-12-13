using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ConnectDesktop.Core.Cast;
using ConnectDesktop.Core.Platform;
using ConnectDesktop.Core.Tv;

namespace ConnectDesktop.Core.Phone;

/// <summary>
/// Servidor HTTP + WebSocket do celular (TcpListener, como o ScreenCastServer). Rotas e protocolo: ver PhoneContracts.cs.
/// A escrita em cada socket é serializada (SemaphoreSlim). Conexões cujo token deixa de valer caem na hora.
/// Nenhum handler lança: erros vão para o log (Debug.WriteLine).
/// </summary>
public sealed class PhoneServer : IPhoneServer
{
    private const int MaxHeaderBytes = 8192;
    private const int MaxBodyBytes = 4 * 1024;
    private const int ReservedHeaderBytes = 10;
    private const int VideoChunkBytes = 256 * 1024;
    private const int NextTimeoutSeconds = 5;
    private const int NoTvDelayMs = 2000;
    private const string NoTvJson = "{\"t\":\"notv\"}";
    private const string ManifestJson =
        "{\"name\":\"Connect Desktop\",\"short_name\":\"Connect Desktop\",\"start_url\":\"/\",\"display\":\"fullscreen\"}";

    private readonly IPhoneAuth _auth;
    private readonly IPhoneActions _actions;
    private readonly Func<CastPreset, IVideoSource> _videoFactory;
    private readonly PhoneCommandDispatcher _dispatcher;
    private readonly object _gate = new();
    private readonly HashSet<Connection> _connections = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _listenCts;
    private Connection? _video;
    private bool _running;
    private int _port;

    /// <summary>Tempo máximo para ler a requisição HTTP (cabeçalho e corpo). Estourou → fecha a conexão.</summary>
    internal TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public PhoneServer(IPhoneAuth auth, IPhoneActions actions, Func<CastPreset, IVideoSource> videoFactory)
    {
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _actions = actions ?? throw new ArgumentNullException(nameof(actions));
        _videoFactory = videoFactory ?? throw new ArgumentNullException(nameof(videoFactory));
        _dispatcher = new PhoneCommandDispatcher(_actions);
        _auth.Changed += OnAuthChanged;
    }

    public event Action? Changed;
    public event Action<string>? Error;

    public bool IsRunning
    {
        get { lock (_gate) return _running; }
    }

    public int Port
    {
        get { lock (_gate) return _port; }
    }

    public int ConnectedCount
    {
        get { lock (_gate) return _connections.Count(c => c.Kind == SocketKind.Control); }
    }

    public Task StartAsync(int port, CancellationToken ct = default)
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

        _ = AcceptLoopAsync(listener, listenToken);
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        TcpListener? listener;
        CancellationTokenSource? listenCts;
        List<Connection> connections;
        bool wasRunning;
        lock (_gate)
        {
            wasRunning = _running;
            listener = _listener;
            listenCts = _listenCts;
            connections = _connections.ToList();
            _connections.Clear();
            _listener = null;
            _listenCts = null;
            _video = null;
            _running = false;
        }

        try
        {
            listenCts?.Cancel();
            listener?.Stop();
        }
        catch (Exception ex)
        {
            Debug.WriteLine("PhoneServer stop: " + ex.Message);
        }

        foreach (Connection conn in connections) conn.Close();
        if (wasRunning || connections.Count > 0) RaiseChanged();
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _auth.Changed -= OnAuthChanged;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(ct);
                client.NoDelay = true;
                _ = Task.Run(() => HandleClientAsync(client, ct));
            }
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            Debug.WriteLine("PhoneServer accept: " + ex.Message);
            RaiseError("Falha ao aceitar conexões do celular: " + ex.Message);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                NetworkStream stream = client.GetStream();
                HttpRequest? request = await ReadRequestAsync(stream, ct);
                if (request == null) return;
                await RouteAsync(client, stream, request, ct);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("PhoneServer conexão: " + ex.GetType().Name + " " + ex.Message);
            }
        }
    }

    private async Task RouteAsync(TcpClient client, NetworkStream stream, HttpRequest req, CancellationToken ct)
    {
        bool isGet = req.Method == "GET";
        if (isGet && req.Path == "/")
        {
            await WriteResponseAsync(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(PhonePage.Html()), ct);
        }
        else if (isGet && req.Path == "/manifest.json")
        {
            await WriteResponseAsync(stream, 200, "application/manifest+json; charset=utf-8", Encoding.UTF8.GetBytes(ManifestJson), ct);
        }
        else if (req.Method == "POST" && req.Path == "/api/pair")
        {
            await PairAsync(client, stream, req, ct);
        }
        else if (isGet && req.Path == "/api/me")
        {
            await MeAsync(stream, req, ct);
        }
        else if (isGet && req.Path == "/ws/ctl")
        {
            await OpenSocketAsync(client, stream, req, SocketKind.Control, ct);
        }
        else if (isGet && req.Path == "/ws/pc")
        {
            await OpenSocketAsync(client, stream, req, SocketKind.Video, ct);
        }
        else if (isGet && req.Path == "/ws/tv")
        {
            await OpenSocketAsync(client, stream, req, SocketKind.TvScreen, ct);
        }
        else
        {
            await WriteResponseAsync(stream, 404, "text/plain; charset=utf-8", Array.Empty<byte>(), ct);
        }
    }

    /// <summary>POST /api/pair: corpo JSON {"code","name"}. 200 com token | 401 código errado | 429 bloqueado.</summary>
    private async Task PairAsync(TcpClient client, NetworkStream stream, HttpRequest req, CancellationToken ct)
    {
        if (req.BodyTooLarge)
        {
            await WriteJsonAsync(stream, 413, "{\"error\":\"size\"}", ct);
            return;
        }

        string? code = null;
        string? name = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(req.Body);
            JsonElement root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                code = CodeValue(root);
                name = StringValue(root, "name");
            }
        }
        catch (JsonException)
        {
            // corpo inválido: trata como código errado
        }

        string deviceName = string.IsNullOrWhiteSpace(name) ? NameFromUserAgent(req.Headers) : name.Trim();
        IPAddress remote = RemoteAddress(client);
        (string Token, string Id)? paired = _auth.TryPair(code ?? "", deviceName, remote, out int lockedSeconds);

        if (paired is { } ok)
        {
            await WriteJsonAsync(stream, 200, JsonSerializer.Serialize(new { token = ok.Token, id = ok.Id }), ct);
        }
        else if (lockedSeconds > 0)
        {
            await WriteJsonAsync(stream, 429, JsonSerializer.Serialize(new { error = "locked", retryAfter = lockedSeconds }), ct);
        }
        else
        {
            await WriteJsonAsync(stream, 401, "{\"error\":\"code\"}", ct);
        }
    }

    /// <summary>GET /api/me?token=...: dados do celular e da TV. 401 se o token não vale.</summary>
    private async Task MeAsync(NetworkStream stream, HttpRequest req, CancellationToken ct)
    {
        PhoneDeviceInfo? device = _auth.Validate(TokenOf(req));
        if (device == null)
        {
            await WriteJsonAsync(stream, 401, "{\"error\":\"token\"}", ct);
            return;
        }

        bool tv = _actions.Tv != null;
        string body = JsonSerializer.Serialize(new
        {
            id = device.Id,
            name = device.Name,
            tv,
            tvName = _actions.TvName ?? ""
        });
        await WriteJsonAsync(stream, 200, body, ct);
    }

    /// <summary>Confere o token e faz o upgrade para WebSocket; depois atende o tipo de conexão.</summary>
    private async Task OpenSocketAsync(TcpClient client, NetworkStream stream, HttpRequest req, SocketKind kind, CancellationToken ct)
    {
        string token = TokenOf(req) ?? "";
        if (_auth.Validate(token) == null)
        {
            await WriteResponseAsync(stream, 401, "text/plain; charset=utf-8", Array.Empty<byte>(), ct);
            return;
        }

        bool upgrade = req.Headers.TryGetValue("Upgrade", out string? upgradeValue)
                       && string.Equals(upgradeValue, "websocket", StringComparison.OrdinalIgnoreCase);
        if (!upgrade || !req.Headers.TryGetValue("Sec-WebSocket-Key", out string? key))
        {
            await WriteResponseAsync(stream, 400, "text/plain; charset=utf-8", Array.Empty<byte>(), ct);
            return;
        }

        string accept = WebSocketFrames.AcceptKey(key);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {accept}\r\n\r\n"), ct);

        var conn = new Connection(kind, token, stream, CancellationTokenSource.CreateLinkedTokenSource(ct));
        lock (_gate) _connections.Add(conn);
        RaiseChanged();

        try
        {
            switch (kind)
            {
                case SocketKind.Control:
                    await ServeControlAsync(conn);
                    break;
                case SocketKind.Video:
                    await ServeVideoAsync(conn, CastPreset.ById(QueryValue(req, "q")));
                    break;
                case SocketKind.TvScreen:
                    await ServeTvAsync(conn);
                    break;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("PhoneServer ws: " + ex.GetType().Name + " " + ex.Message);
        }
        finally
        {
            conn.Close();
            bool removed;
            lock (_gate)
            {
                removed = _connections.Remove(conn);
                if (_video == conn) _video = null;
            }
            conn.DisposeCancellation();
            if (removed) RaiseChanged();
        }
    }

    /// <summary>Controle: manda hello, repassa TvChanged e executa os comandos recebidos.</summary>
    private async Task ServeControlAsync(Connection conn)
    {
        Action tvHandler = () => _ = conn.TrySendAsync(TextFrame(TvStateJson()));
        _actions.TvChanged += tvHandler;
        try
        {
            ScreenBounds bounds = _actions.DesktopBounds;
            string hello = JsonSerializer.Serialize(new
            {
                t = "hello",
                w = bounds.Width,
                h = bounds.Height,
                tv = _actions.Tv != null
            });
            await conn.TrySendAsync(TextFrame(hello));

            while (!conn.Cts.IsCancellationRequested)
            {
                var frame = await WebSocketFrames.ReadClientFrameAsync(conn.Stream, conn.Cts.Token);
                if (frame == null || frame.Value.opcode == 0x8) break;
                if (frame.Value.opcode == 0x1)
                {
                    _dispatcher.Handle(Encoding.UTF8.GetString(frame.Value.payload));
                }
            }
        }
        finally
        {
            _actions.TvChanged -= tvHandler;
        }
    }

    /// <summary>Vídeo do PC: uma fonte por conexão; uma conexão nova derruba a anterior.</summary>
    private async Task ServeVideoAsync(Connection conn, CastPreset preset)
    {
        Connection? previous;
        lock (_gate)
        {
            previous = _video;
            _video = conn;
        }
        previous?.Close();

        IVideoSource? source = null;
        try
        {
            try
            {
                source = _videoFactory(preset);
                await source.StartAsync(preset, conn.Cts.Token);
            }
            catch (CastUnavailableException ex)
            {
                RaiseError(ex.Message);
                await conn.TrySendAsync(WebSocketFrames.CloseFrame());
                return;
            }

            Task copy = CopyVideoAsync(source.Output, conn);
            Task read = ReadVideoClientAsync(conn);
            await Task.WhenAny(copy, read);
            await conn.TrySendAsync(WebSocketFrames.CloseFrame());
            conn.Close();
            await Task.WhenAll(copy, read);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("PhoneServer vídeo: " + ex.GetType().Name + " " + ex.Message);
        }
        finally
        {
            conn.Close();
            await DisposeSourceAsync(source);
        }
    }

    /// <summary>Copia o fMP4 da fonte para o socket, um quadro binário por leitura (mesmo padrão do ScreenCastServer).</summary>
    private static async Task CopyVideoAsync(Stream output, Connection conn)
    {
        byte[] frame = new byte[ReservedHeaderBytes + VideoChunkBytes];
        try
        {
            while (!conn.Cts.IsCancellationRequested)
            {
                int r = await output.ReadAsync(frame.AsMemory(ReservedHeaderBytes, VideoChunkBytes), conn.Cts.Token);
                if (r <= 0) break;

                byte[] header = WebSocketFrames.BinaryHeader(r);
                int offset = ReservedHeaderBytes - header.Length;
                header.CopyTo(frame, offset);
                await conn.SendAsync(frame.AsMemory(offset, header.Length + r));
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("PhoneServer envio de vídeo: " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>Lê do cliente do vídeo (stats opcionais, ignoradas); fecha quando ele sai.</summary>
    private static async Task ReadVideoClientAsync(Connection conn)
    {
        try
        {
            while (true)
            {
                var frame = await WebSocketFrames.ReadClientFrameAsync(conn.Stream, conn.Cts.Token);
                if (frame == null || frame.Value.opcode == 0x8) break;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("PhoneServer leitura de vídeo: " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>Tela da TV: um JPEG por vez; o próximo sai quando o cliente manda "next" (ou após 5 s).</summary>
    private async Task ServeTvAsync(Connection conn)
    {
        var nextSignal = new SemaphoreSlim(0, 1);
        Task reader = ReadTvClientAsync(conn, nextSignal);
        try
        {
            while (!conn.Cts.IsCancellationRequested)
            {
                ILgTvClient? tv = _actions.Tv;
                if (tv == null)
                {
                    await conn.TrySendAsync(TextFrame(NoTvJson));
                    await Task.Delay(NoTvDelayMs, conn.Cts.Token);
                    continue;
                }

                byte[]? jpeg = await tv.CaptureScreenAsync(conn.Cts.Token);
                if (jpeg is { Length: > 0 }) await conn.SendAsync(BinaryFrame(jpeg));
                await nextSignal.WaitAsync(TimeSpan.FromSeconds(NextTimeoutSeconds), conn.Cts.Token);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("PhoneServer tela da TV: " + ex.GetType().Name + " " + ex.Message);
        }
        finally
        {
            conn.Close();
        }
        await reader;
    }

    /// <summary>Lê o texto "next" do cliente da TV; fecha a conexão quando o cliente sai.</summary>
    private static async Task ReadTvClientAsync(Connection conn, SemaphoreSlim nextSignal)
    {
        try
        {
            while (true)
            {
                var frame = await WebSocketFrames.ReadClientFrameAsync(conn.Stream, conn.Cts.Token);
                if (frame == null || frame.Value.opcode == 0x8) break;
                if (frame.Value.opcode == 0x1 && Encoding.UTF8.GetString(frame.Value.payload) == "next")
                {
                    if (nextSignal.CurrentCount == 0)
                    {
                        try
                        {
                            nextSignal.Release();
                        }
                        catch (SemaphoreFullException)
                        {
                            // já havia um "next" pendente
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("PhoneServer leitura da TV: " + ex.GetType().Name + " " + ex.Message);
        }
        finally
        {
            conn.Close();
        }
    }

    /// <summary>Revalida as conexões quando a autorização muda; quem perdeu o token cai.</summary>
    private void OnAuthChanged()
    {
        List<Connection> snapshot;
        lock (_gate) snapshot = _connections.ToList();
        foreach (Connection conn in snapshot)
        {
            if (_auth.Validate(conn.Token) != null) continue;
            Debug.WriteLine("PhoneServer: token revogado, derrubando conexão " + conn.Kind);
            conn.Close();
        }
    }

    private string TvStateJson() =>
        JsonSerializer.Serialize(new { t = "tv", on = _actions.Tv != null });

    private static string? TokenOf(HttpRequest req) => QueryValue(req, "token");

    private static string? QueryValue(HttpRequest req, string name) =>
        req.Query.TryGetValue(name, out string? value) ? value : null;

    private static string? CodeValue(JsonElement root)
    {
        if (!root.TryGetProperty("code", out JsonElement v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null
        };
    }

    private static string? StringValue(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Nome padrão pelo User-Agent quando o celular não manda "name". Sem pista, vazio (o PhoneAuth põe "Celular").</summary>
    private static string NameFromUserAgent(IReadOnlyDictionary<string, string> headers)
    {
        if (!headers.TryGetValue("User-Agent", out string? agent)) return "";
        if (agent.Contains("iPhone", StringComparison.OrdinalIgnoreCase)) return "iPhone";
        if (agent.Contains("Android", StringComparison.OrdinalIgnoreCase)) return "Android";
        return "";
    }

    private static IPAddress RemoteAddress(TcpClient client) =>
        (client.Client.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.None;

    /// <summary>Lê a requisição com limite de tempo (<see cref="RequestTimeout"/>); estourou → null (a conexão é fechada).</summary>
    private async Task<HttpRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readCts.CancelAfter(RequestTimeout);
        try
        {
            return await ReadRequestCoreAsync(stream, readCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Debug.WriteLine("PhoneServer: tempo esgotado lendo a requisição");
            return null;
        }
    }

    private static async Task<HttpRequest?> ReadRequestCoreAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] buffer = new byte[MaxHeaderBytes];
        int length = 0;
        int headerEnd;
        while (true)
        {
            headerEnd = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            if (headerEnd >= 0) break;
            if (length == buffer.Length) return null;

            int n = await stream.ReadAsync(buffer.AsMemory(length, buffer.Length - length), ct);
            if (n <= 0) return null;
            length += n;
        }

        string[] lines = Encoding.ASCII.GetString(buffer, 0, headerEnd).Split("\r\n");
        string[] requestLine = lines[0].Split(' ');
        if (requestLine.Length < 2) return null;

        string target = requestLine[1];
        int q = target.IndexOf('?');
        string path = q >= 0 ? target[..q] : target;
        string query = q >= 0 ? target[(q + 1)..] : "";

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }

        var queryValues = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            string key = Uri.UnescapeDataString(eq >= 0 ? pair[..eq] : pair);
            queryValues[key] = eq >= 0 ? Uri.UnescapeDataString(pair[(eq + 1)..]) : "";
        }

        int contentLength = 0;
        if (headers.TryGetValue("Content-Length", out string? lengthText) && !int.TryParse(lengthText, out contentLength))
            return null;
        if (contentLength < 0) return null;

        bool tooLarge = contentLength > MaxBodyBytes;
        byte[] body = Array.Empty<byte>();
        if (!tooLarge && contentLength > 0)
        {
            body = new byte[contentLength];
            int bodyStart = headerEnd + 4;
            int have = Math.Min(length - bodyStart, contentLength);
            if (have > 0) Array.Copy(buffer, bodyStart, body, 0, have);
            if (have < contentLength) await stream.ReadExactlyAsync(body.AsMemory(have), ct);
        }

        return new HttpRequest(requestLine[0], path, queryValues, headers, body, tooLarge);
    }

    private static Task WriteJsonAsync(NetworkStream stream, int status, string json, CancellationToken ct) =>
        WriteResponseAsync(stream, status, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json), ct);

    private static async Task WriteResponseAsync(NetworkStream stream, int status, string contentType, byte[] body, CancellationToken ct)
    {
        byte[] head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {Reason(status)}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "Connection: close\r\n\r\n");
        await stream.WriteAsync(head, ct);
        if (body.Length > 0) await stream.WriteAsync(body, ct);
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK",
        400 => "Bad Request",
        401 => "Unauthorized",
        404 => "Not Found",
        413 => "Payload Too Large",
        429 => "Too Many Requests",
        _ => "Internal Server Error"
    };

    private static byte[] TextFrame(string json) => BuildFrame(0x81, Encoding.UTF8.GetBytes(json));

    private static byte[] BinaryFrame(byte[] payload) => BuildFrame(0x82, payload);

    /// <summary>Quadro do servidor (sem máscara) com o byte de opcode dado.</summary>
    private static byte[] BuildFrame(byte firstByte, byte[] payload)
    {
        byte[] header = WebSocketFrames.BinaryHeader(payload.Length);
        header[0] = firstByte;
        byte[] frame = new byte[header.Length + payload.Length];
        header.CopyTo(frame, 0);
        payload.CopyTo(frame, header.Length);
        return frame;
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
            Debug.WriteLine("PhoneServer fonte: " + ex.Message);
        }
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            Debug.WriteLine("PhoneServer evento: " + ex.Message);
        }
    }

    private void RaiseError(string message)
    {
        try
        {
            Error?.Invoke(message);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("PhoneServer evento de erro: " + ex.Message);
        }
    }

    private enum SocketKind
    {
        Control,
        Video,
        TvScreen
    }

    private sealed record HttpRequest(
        string Method,
        string Path,
        IReadOnlyDictionary<string, string> Query,
        IReadOnlyDictionary<string, string> Headers,
        byte[] Body,
        bool BodyTooLarge);

    /// <summary>Uma conexão WebSocket aberta. A escrita é serializada por _writeGate.</summary>
    private sealed class Connection
    {
        private readonly SemaphoreSlim _writeGate = new(1, 1);

        public Connection(SocketKind kind, string token, NetworkStream stream, CancellationTokenSource cts)
        {
            Kind = kind;
            Token = token;
            Stream = stream;
            Cts = cts;
        }

        public SocketKind Kind { get; }
        public string Token { get; }
        public NetworkStream Stream { get; }
        public CancellationTokenSource Cts { get; }

        /// <summary>Envia um quadro já montado. Usa o lock de escrita (várias threads podem enviar).</summary>
        public async Task SendAsync(ReadOnlyMemory<byte> data)
        {
            await _writeGate.WaitAsync();
            try
            {
                await Stream.WriteAsync(data);
            }
            finally
            {
                _writeGate.Release();
            }
        }

        /// <summary>Como SendAsync, mas engole falhas (conexão já fechada) e grava no log.</summary>
        public async Task TrySendAsync(byte[] frame)
        {
            try
            {
                await SendAsync(frame);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("PhoneServer envio: " + ex.GetType().Name + " " + ex.Message);
            }
        }

        /// <summary>Cancela as leituras e fecha o socket. Pode ser chamado várias vezes.</summary>
        public void Close()
        {
            try
            {
                Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // já descartado
            }

            try
            {
                Stream.Close();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("PhoneServer fechar: " + ex.Message);
            }
        }

        /// <summary>Libera o CancellationTokenSource (depois que os loops terminaram).</summary>
        public void DisposeCancellation()
        {
            try
            {
                Cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // já descartado
            }
        }
    }
}
