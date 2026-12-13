// Dono: g01. Cliente SSAP da TV LG webOS sobre WebSocket (conexão, registro, comandos e soquete de ponteiro).
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace ConnectDesktop.Core.Tv;

public sealed class LgTvClient : ILgTvClient
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RegisterTimeout = TimeSpan.FromSeconds(60);
    private const int PointerQueueCapacity = 256;
    private const string RegisterId = "register_0";

    private readonly object _gate = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    // Download das fotos da TV: um único cliente reutilizado, aceitando o certificado autoassinado da TV.
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, _, _, _) => true,
        },
    })
    {
        Timeout = TimeSpan.FromSeconds(5),
    };
    private readonly Dictionary<string, TaskCompletionSource<JsonElement>> _pending = new();

    private volatile TvConnectionState _state = TvConnectionState.Disconnected;
    private TvInfo? _tv;

    // Estado da sessão atual; protegido por _gate.
    private int _gen;          // 0 = nenhuma sessão ativa
    private int _genCounter;
    private ClientWebSocket? _ws;
    private ClientWebSocket? _pointerWs;
    private Channel<string>? _pointerChannel;
    private CancellationTokenSource? _readCts;
    private TaskCompletionSource<string?>? _registerTcs;

    private int _nextId;
    private bool _disposed;

    public TvBrand Brand => TvBrand.LgWebOs;
    public TvCapabilities Capabilities => TvCapabilities.Remote | TvCapabilities.Pointer | TvCapabilities.Text | TvCapabilities.Apps
        | TvCapabilities.OpenUrl | TvCapabilities.ScreenCapture | TvCapabilities.CastScreen | TvCapabilities.Toast | TvCapabilities.Power;
    /// <summary>A LG pareia pelo aviso na TV, sem código.</summary>
    public Task<bool> SubmitPairingCodeAsync(string code) => Task.FromResult(false);

    public TvConnectionState State => _state;
    public TvInfo? Tv => _tv;
    public event Action<TvConnectionState>? StateChanged;

    public async Task<string> ConnectAsync(TvInfo tv, string? clientKey, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tv);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await DisconnectAsync();
        _tv = tv;
        SetState(TvConnectionState.Connecting);

        int gen;
        lock (_gate)
            gen = _gen = ++_genCounter;

        try
        {
            var (ws, secure) = await OpenMainSocketAsync(tv.Host, ct);
            var readCts = new CancellationTokenSource();
            lock (_gate)
            {
                if (_gen != gen)
                {
                    // Sessão substituída ou desconectada enquanto conectava: descarta o socket recém-aberto.
                    readCts.Dispose();
                    ws.Dispose();
                    throw new IOException("Conexão com a TV cancelada.");
                }
                _ws = ws;
                _readCts = readCts;
            }
            _ = Task.Run(() => ReadLoopAsync(ws, gen, readCts.Token));

            // Registro: a TV pode pedir aceite na tela (WaitingForPairing) e responde com "registered".
            var registerTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
                _registerTcs = registerTcs;
            await SendTextAsync(ws, LgTvProtocol.BuildRegister(clientKey), ct);
            var key = await registerTcs.Task.WaitAsync(RegisterTimeout, ct);
            key ??= clientKey ?? string.Empty;

            // Soquete de ponteiro: falha aqui não derruba a conexão (só os comandos de ponteiro ficam sem efeito).
            var pointerWs = await OpenPointerSocketAsync(tv.Host, secure, gen, ct);
            if (pointerWs != null)
            {
                var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(PointerQueueCapacity)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                });
                lock (_gate)
                {
                    if (_gen != gen)
                    {
                        pointerWs.Dispose();
                        throw new IOException("Conexão com a TV cancelada.");
                    }
                    _pointerWs = pointerWs;
                    _pointerChannel = channel;
                }
                _ = Task.Run(() => PointerSendLoopAsync(pointerWs, channel.Reader, gen));
                _ = Task.Run(() => PointerReadLoopAsync(pointerWs, gen));
            }

            lock (_gate)
            {
                if (_gen != gen)
                    throw new IOException("Conexão com a TV perdida.");
            }
            SetState(TvConnectionState.Connected);
            return key;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"LG TV: falha ao conectar em {tv.Host}: {ex.Message}");
            // Só derruba se esta ainda for a sessão atual; sessão substituída já foi limpa por quem a trocou.
            bool mine;
            lock (_gate)
            {
                mine = _gen == gen;
                if (mine)
                    _gen = 0;
            }
            if (mine)
                await TeardownAsync(graceful: false);
            throw;
        }
    }

    public async Task DisconnectAsync()
    {
        lock (_gate)
            _gen = 0;
        await TeardownAsync(graceful: true);
    }

    // ---- comandos SSAP ----

    public Task VolumeUpAsync() => CommandAsync("ssap://audio/volumeUp", null);

    public Task VolumeDownAsync() => CommandAsync("ssap://audio/volumeDown", null);

    public Task SetMuteAsync(bool mute) => CommandAsync("ssap://audio/setMute", new { mute });

    public Task ChannelUpAsync() => CommandAsync("ssap://tv/channelUp", null);

    public Task ChannelDownAsync() => CommandAsync("ssap://tv/channelDown", null);

    public Task TurnOffAsync() => CommandAsync("ssap://system/turnOff", null);

    public Task OpenUrlAsync(string url) => CommandAsync("ssap://system.launcher/open", new { target = url });

    public Task LaunchAppAsync(string appId) => CommandAsync("ssap://system.launcher/launch", new { id = appId });

    public async Task<IReadOnlyList<TvApp>> ListAppsAsync()
    {
        if (State != TvConnectionState.Connected)
            return Array.Empty<TvApp>();
        try
        {
            var payload = await RequestAsync("ssap://com.webos.applicationManager/listLaunchPoints", null, default);
            return LgTvProtocol.ParseLaunchPoints(payload);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"LG TV: falha ao listar apps: {ex.Message}");
            return Array.Empty<TvApp>();
        }
    }

    public Task InsertTextAsync(string text) =>
        CommandAsync("ssap://com.webos.service.ime/insertText", new { text, replace = false });

    public Task SendEnterAsync() => CommandAsync("ssap://com.webos.service.ime/sendEnterKey", null);

    public Task DeleteCharactersAsync(int count) =>
        CommandAsync("ssap://com.webos.service.ime/deleteCharacters", new { count });

    public Task ShowToastAsync(string message) => CommandAsync("ssap://system.notifications/createToast", new { message });

    // Capturas em excesso (ou duas ao mesmo tempo) travam o processamento de vídeo da LG: o vídeo fica preto,
    // só com áudio, até tirar a TV da tomada. Por isso: uma captura por vez, no máximo 1 por segundo e,
    // depois de uma falha, 5 s de pausa.
    private static readonly TimeSpan CaptureMinInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CaptureFailurePause = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim _captureGate = new(1, 1);
    private DateTime _nextCaptureUtc = DateTime.MinValue;

    public async Task<byte[]?> CaptureScreenAsync(CancellationToken ct = default)
    {
        if (State != TvConnectionState.Connected || _disposed)
            return null;
        await _captureGate.WaitAsync(ct);
        try
        {
            var wait = _nextCaptureUtc - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
            if (State != TvConnectionState.Connected || _disposed)
                return null;
            var result = await CaptureOnceAsync(ct);
            _nextCaptureUtc = DateTime.UtcNow + (result is null ? CaptureFailurePause : CaptureMinInterval);
            return result;
        }
        finally
        {
            _captureGate.Release();
        }
    }

    private async Task<byte[]?> CaptureOnceAsync(CancellationToken ct)
    {
        try
        {
            var payload = await RequestAsync("ssap://tv/executeOneShot", null, ct);
            var imageUri = GetString(payload, "imageUri");
            if (string.IsNullOrEmpty(imageUri))
            {
                Debug.WriteLine("LG TV: executeOneShot não devolveu imageUri.");
                return null;
            }

            // A URL é sempre a mesma: o parâmetro de tempo e o no-cache evitam pegar a foto em cache.
            var separator = imageUri.Contains('?') ? '&' : '?';
            var url = imageUri + separator + "t=" + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            using var response = await _http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsByteArrayAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"LG TV: falha ao capturar a tela: {ex.Message}");
            return null;
        }
    }

    // ---- soquete de ponteiro ----

    public void PointerMove(int dx, int dy) => EnqueuePointer(LgTvProtocol.PointerMove(dx, dy));

    public void PointerClick() => EnqueuePointer(LgTvProtocol.PointerClick());

    public void PointerScroll(int dx, int dy) => EnqueuePointer(LgTvProtocol.PointerScroll(dx, dy));

    public void Button(TvButton button) => EnqueuePointer(LgTvProtocol.PointerButton(button));

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        await DisconnectAsync();
        _http.Dispose();
    }

    // ---- internos ----

    private async Task CommandAsync(string uri, object? payload)
    {
        if (State != TvConnectionState.Connected)
            return;
        try
        {
            await RequestAsync(uri, payload, default);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"LG TV: falha em {uri}: {ex.Message}");
        }
    }

    private void EnqueuePointer(string message)
    {
        Channel<string>? channel;
        lock (_gate)
            channel = _pointerChannel;
        channel?.Writer.TryWrite(message);
    }

    private async Task<JsonElement> RequestAsync(string uri, object? payload, CancellationToken ct)
    {
        ClientWebSocket? ws;
        lock (_gate)
            ws = _ws;
        if (ws == null)
            throw new IOException("TV não conectada.");

        var id = "req_" + Interlocked.Increment(ref _nextId).ToString(CultureInfo.InvariantCulture);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending)
            _pending[id] = tcs;
        try
        {
            await SendTextAsync(ws, LgTvProtocol.BuildRequest(id, uri, payload), ct);
            return await tcs.Task.WaitAsync(RequestTimeout, ct);
        }
        finally
        {
            lock (_pending)
                _pending.Remove(id);
        }
    }

    private async Task SendTextAsync(ClientWebSocket ws, string text, CancellationToken ct)
    {
        // ClientWebSocket não aceita SendAsync concorrente: envios são serializados.
        var bytes = Encoding.UTF8.GetBytes(text);
        await _sendLock.WaitAsync(ct);
        try
        {
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private static async Task<(ClientWebSocket Ws, bool Secure)> OpenMainSocketAsync(string host, CancellationToken ct)
    {
        try
        {
            var ws = await OpenSocketAsync($"wss://{host}:3001", ct);
            return (ws, true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Debug.WriteLine($"LG TV: wss://{host}:3001 falhou, tentando ws://: {ex.Message}");
        }

        try
        {
            var ws = await OpenSocketAsync($"ws://{host}:3000", ct);
            return (ws, false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw new IOException($"Não foi possível conectar na TV {host}.", ex);
        }
    }

    private static async Task<ClientWebSocket> OpenSocketAsync(string url, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ConnectTimeout);
            await ws.ConnectAsync(new Uri(url), timeout.Token);
            return ws;
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }

    /// <summary>Pede o endereço do soquete de ponteiro e abre a conexão. Devolve null se falhar.</summary>
    private async Task<ClientWebSocket?> OpenPointerSocketAsync(string host, bool secure, int gen, CancellationToken ct)
    {
        ClientWebSocket? pointerWs = null;
        try
        {
            var payload = await RequestAsync("ssap://com.webos.service.networkinput/getPointerInputSocket", null, ct);
            var socketPath = payload.ValueKind == JsonValueKind.Object
                && payload.TryGetProperty("socketPath", out var sp) && sp.ValueKind == JsonValueKind.String
                    ? sp.GetString()
                    : null;
            if (string.IsNullOrEmpty(socketPath))
            {
                Debug.WriteLine("LG TV: a TV não devolveu socketPath do ponteiro.");
                return null;
            }

            var url = LgTvProtocol.RewritePointerUrl(socketPath, secure, host);
            pointerWs = await OpenSocketAsync(url, ct);
            return pointerWs;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"LG TV: soquete de ponteiro indisponível: {ex.Message}");
            pointerWs?.Dispose();
            return null;
        }
    }

    private async Task ReadLoopAsync(ClientWebSocket ws, int gen, CancellationToken ct)
    {
        var buffer = new byte[8192];
        try
        {
            while (true)
            {
                var text = await ReceiveTextAsync(ws, buffer, ct);
                if (text == null)
                    break;
                DispatchMessage(text);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"LG TV: leitura encerrada: {ex.Message}");
        }
        await OnSocketLostAsync(gen);
    }

    private async Task PointerReadLoopAsync(ClientWebSocket ws, int gen)
    {
        var buffer = new byte[1024];
        try
        {
            // Mensagens do soquete de ponteiro não são usadas: só detecta a queda.
            while (await ReceiveTextAsync(ws, buffer, default) != null)
            {
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"LG TV: soquete de ponteiro encerrado: {ex.Message}");
        }
        await OnSocketLostAsync(gen);
    }

    private async Task PointerSendLoopAsync(ClientWebSocket ws, ChannelReader<string> reader, int gen)
    {
        try
        {
            await foreach (var message in reader.ReadAllAsync())
            {
                await ws.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"LG TV: falha ao enviar ao ponteiro: {ex.Message}");
            await OnSocketLostAsync(gen);
        }
    }

    /// <summary>Lê uma mensagem de texto completa. Devolve null se o servidor fechar a conexão.</summary>
    private static async Task<string?> ReceiveTextAsync(ClientWebSocket ws, byte[] buffer, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        while (true)
        {
            var result = await ws.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                break;
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private void DispatchMessage(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var type = GetString(root, "type");
            var id = GetString(root, "id");
            if (id == null)
                return;

            if (id == RegisterId)
            {
                HandleRegister(root, type);
                return;
            }

            TaskCompletionSource<JsonElement>? tcs;
            lock (_pending)
            {
                if (!_pending.TryGetValue(id, out tcs))
                    return;
                _pending.Remove(id);
            }

            if (type == "error")
                tcs.TrySetException(new InvalidOperationException(DescribeError(root)));
            else
                tcs.TrySetResult(GetPayload(root).Clone());
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"LG TV: mensagem inválida: {ex.Message}");
        }
    }

    private void HandleRegister(JsonElement root, string? type)
    {
        TaskCompletionSource<string?>? tcs;
        lock (_gate)
            tcs = _registerTcs;
        if (tcs == null)
            return;

        switch (type)
        {
            case "response":
                var payload = GetPayload(root);
                if (GetString(payload, "pairingType") == "PROMPT")
                    SetState(TvConnectionState.WaitingForPairing);
                break;
            case "registered":
                tcs.TrySetResult(GetString(GetPayload(root), "client-key"));
                break;
            case "error":
                tcs.TrySetException(new InvalidOperationException(DescribeError(root)));
                break;
        }
    }

    private async Task OnSocketLostAsync(int gen)
    {
        // Só a sessão atual derruba a conexão; teardown já feito ou sessão antiga são ignorados.
        lock (_gate)
        {
            if (_gen != gen)
                return;
            _gen = 0;
        }
        Debug.WriteLine("LG TV: conexão perdida.");
        await TeardownAsync(graceful: false);
    }

    private async Task TeardownAsync(bool graceful)
    {
        ClientWebSocket? ws;
        ClientWebSocket? pointerWs;
        Channel<string>? channel;
        CancellationTokenSource? readCts;
        TaskCompletionSource<string?>? registerTcs;
        lock (_gate)
        {
            ws = _ws;
            pointerWs = _pointerWs;
            channel = _pointerChannel;
            readCts = _readCts;
            registerTcs = _registerTcs;
            _ws = null;
            _pointerWs = null;
            _pointerChannel = null;
            _readCts = null;
            _registerTcs = null;
        }

        channel?.Writer.TryComplete();
        try
        {
            readCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Já cancelado e descartado.
        }

        if (graceful)
        {
            await CloseQuietlyAsync(pointerWs);
            await CloseQuietlyAsync(ws);
        }
        pointerWs?.Dispose();
        ws?.Dispose();

        FailPending();
        registerTcs?.TrySetException(new IOException("Conexão com a TV encerrada."));
        SetState(TvConnectionState.Disconnected);
    }

    private static async Task CloseQuietlyAsync(ClientWebSocket? ws)
    {
        if (ws == null)
            return;
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"LG TV: fechamento encerrado sem aviso: {ex.Message}");
        }
    }

    private void FailPending()
    {
        List<TaskCompletionSource<JsonElement>> waiting;
        lock (_pending)
        {
            waiting = _pending.Values.ToList();
            _pending.Clear();
        }
        foreach (var tcs in waiting)
            tcs.TrySetException(new IOException("Conexão com a TV encerrada."));
    }

    private void SetState(TvConnectionState state)
    {
        if (_state == state)
            return;
        _state = state;
        StateChanged?.Invoke(state);
    }

    private static JsonElement GetPayload(JsonElement root)
    {
        return root.TryGetProperty("payload", out var payload) ? payload : root;
    }

    private static string DescribeError(JsonElement root)
    {
        var error = root.TryGetProperty("error", out var e) ? e.GetRawText() : string.Empty;
        var payload = root.TryGetProperty("payload", out var p) ? p.GetRawText() : string.Empty;
        return $"Erro da TV: {error} {payload}".Trim();
    }

    private static string? GetString(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }
}
