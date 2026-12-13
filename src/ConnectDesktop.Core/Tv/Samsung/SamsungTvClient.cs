// Dono: g14. Cliente da TV Samsung Tizen (2016+) pela API samsung.remote.control (WebSocket wss 8002 / ws 8001).
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace ConnectDesktop.Core.Tv.Samsung;

public sealed class SamsungTvClient : ITvClient
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PairingTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan AppsTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(5);
    /// <summary>Intervalo mínimo entre movimentos enviados (até ~58 msg/s, abaixo do limite de 60).</summary>
    private static readonly TimeSpan MoveInterval = TimeSpan.FromMilliseconds(17);
    private const int QueueCapacity = 256;

    private readonly object _gate = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly HttpClient _http = new() { Timeout = HttpTimeout };
    private readonly Func<TvInfo, string?, Uri[]> _uris;

    private volatile TvConnectionState _state = TvConnectionState.Disconnected;
    private TvInfo? _tv;

    // Estado da sessão atual; protegido por _gate.
    private int _gen;          // 0 = nenhuma sessão ativa
    private int _genCounter;
    private ClientWebSocket? _ws;
    private Channel<QueueItem>? _channel;
    private TaskCompletionSource<string?>? _connectTcs;
    private TaskCompletionSource<IReadOnlyList<TvApp>>? _appsTcs;

    private bool _disposed;

    public SamsungTvClient() : this(DefaultUris)
    {
    }

    /// <summary>Construtor para testes: <paramref name="uris"/> devolve, em ordem, os endereços a tentar (recebe o host e a credencial).</summary>
    internal SamsungTvClient(Func<TvInfo, string?, Uri[]> uris)
    {
        _uris = uris ?? throw new ArgumentNullException(nameof(uris));
    }

    public TvBrand Brand => TvBrand.SamsungTizen;
    public TvCapabilities Capabilities => TvCapabilities.Remote | TvCapabilities.Pointer | TvCapabilities.Text | TvCapabilities.Apps
        | TvCapabilities.OpenUrl | TvCapabilities.CastScreen | TvCapabilities.Power;

    /// <summary>A Samsung pareia pelo aviso na TV, sem código.</summary>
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
            var ws = await OpenChannelAsync(tv, clientKey, ct);
            var connectTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                if (_gen != gen)
                {
                    // Sessão substituída ou desconectada enquanto conectava: descarta o socket recém-aberto.
                    ws.Dispose();
                    throw new IOException("Conexão com a TV cancelada.");
                }
                _ws = ws;
                _connectTcs = connectTcs;
            }
            _ = Task.Run(() => ReadLoopAsync(ws, gen));

            // Sem credencial salva a TV mostra o aviso "Permitir?" e só responde depois do aceite.
            if (string.IsNullOrEmpty(clientKey))
                SetState(TvConnectionState.WaitingForPairing);

            var token = await connectTcs.Task.WaitAsync(PairingTimeout, ct);
            lock (_gate)
            {
                if (_gen != gen)
                    throw new IOException("Conexão com a TV perdida.");
                _connectTcs = null;
            }

            var channel = Channel.CreateBounded<QueueItem>(new BoundedChannelOptions(QueueCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
            });
            lock (_gate)
            {
                if (_gen != gen)
                    throw new IOException("Conexão com a TV perdida.");
                _channel = channel;
            }
            _ = Task.Run(() => SendLoopAsync(ws, channel.Reader, gen));

            SetState(TvConnectionState.Connected);
            return token ?? clientKey ?? string.Empty;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Samsung TV: falha ao conectar em {tv.Host}: {ex.Message}");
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

    // ---- comandos ----

    public Task VolumeUpAsync() => SendCommandAsync(SamsungProtocol.BuildKey(SamsungProtocol.KeyFor(TvButton.VolumeUp)));

    public Task VolumeDownAsync() => SendCommandAsync(SamsungProtocol.BuildKey(SamsungProtocol.KeyFor(TvButton.VolumeDown)));

    /// <summary>A tecla KEY_MUTE alterna o mudo na TV; o estado atual não é conhecido, então é sempre enviada.</summary>
    public Task SetMuteAsync(bool mute) => SendCommandAsync(SamsungProtocol.BuildKey(SamsungProtocol.KeyFor(TvButton.Mute)));

    public Task ChannelUpAsync() => SendCommandAsync(SamsungProtocol.BuildKey(SamsungProtocol.KeyFor(TvButton.ChannelUp)));

    public Task ChannelDownAsync() => SendCommandAsync(SamsungProtocol.BuildKey(SamsungProtocol.KeyFor(TvButton.ChannelDown)));

    public Task TurnOffAsync() => SendCommandAsync(SamsungProtocol.BuildKey(SamsungProtocol.KeyPower));

    public async Task OpenUrlAsync(string url)
    {
        if (State != TvConnectionState.Connected)
            return;
        try
        {
            await SendAsync(SamsungProtocol.BuildOpenUrl(url), default);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Samsung TV: falha ao abrir o link pelo canal: {ex.Message}");
            await OpenUrlByRestAsync(url);
        }
    }

    public async Task LaunchAppAsync(string appId)
    {
        await SendCommandAsync(SamsungProtocol.BuildLaunchApp(appId));
    }

    public async Task<IReadOnlyList<TvApp>> ListAppsAsync()
    {
        if (State != TvConnectionState.Connected)
            return Array.Empty<TvApp>();

        var tcs = new TaskCompletionSource<IReadOnlyList<TvApp>>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
            _appsTcs = tcs;
        try
        {
            await SendAsync(SamsungProtocol.BuildListApps(), default);
            return await tcs.Task.WaitAsync(AppsTimeout);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Samsung TV: falha ao listar apps: {ex.Message}");
            return Array.Empty<TvApp>();
        }
        finally
        {
            lock (_gate)
            {
                if (_appsTcs == tcs)
                    _appsTcs = null;
            }
        }
    }

    public Task InsertTextAsync(string text) => SendCommandAsync(SamsungProtocol.BuildText(text));

    public Task SendEnterAsync() => SendCommandAsync(SamsungProtocol.BuildEnter());

    /// <summary>A Samsung não tem comando de apagar: envia KEY_BACKSPACE <paramref name="count"/> vezes.</summary>
    public async Task DeleteCharactersAsync(int count)
    {
        if (State != TvConnectionState.Connected || count <= 0)
            return;
        try
        {
            var message = SamsungProtocol.BuildKey(SamsungProtocol.KeyBackspace);
            for (var i = 0; i < count; i++)
                await SendAsync(message, default);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Samsung TV: falha ao apagar caracteres: {ex.Message}");
        }
    }

    /// <summary>Sem API de aviso na Samsung: não faz nada.</summary>
    public Task ShowToastAsync(string message) => Task.CompletedTask;

    /// <summary>Sem captura de tela pela API de controle: devolve null.</summary>
    public Task<byte[]?> CaptureScreenAsync(CancellationToken ct = default) => Task.FromResult<byte[]?>(null);

    // ---- ponteiro e teclas (síncronos: só põem numa fila) ----

    public void PointerMove(int dx, int dy)
    {
        if (dx == 0 && dy == 0)
            return;
        Enqueue(new QueueItem(null, true, dx, dy));
    }

    public void PointerClick() => Enqueue(new QueueItem(SamsungProtocol.BuildClick(), false, 0, 0));

    /// <summary>Sem API de rolagem: cada clique vira KEY_UP (dy positivo) ou KEY_DOWN (dy negativo).</summary>
    public void PointerScroll(int dx, int dy)
    {
        if (dy == 0)
            return;
        var message = SamsungProtocol.BuildKey(dy > 0 ? SamsungProtocol.KeyUp : SamsungProtocol.KeyDown);
        var clicks = Math.Abs((long)dy);
        for (long i = 0; i < clicks; i++)
            Enqueue(new QueueItem(message, false, 0, 0));
    }

    public void Button(TvButton button)
    {
        // Botão fora do enum: ignora (comandos nunca lançam).
        if (!Enum.IsDefined(button))
            return;
        Enqueue(new QueueItem(SamsungProtocol.BuildKey(SamsungProtocol.KeyFor(button)), false, 0, 0));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        await DisconnectAsync();
        _http.Dispose();
    }

    // ---- internos ----

    /// <summary>Endereços de conexão: wss 8002 (com token, se houver) e, se falhar, ws 8001 (modelos 2016/2017, sem token).</summary>
    private static Uri[] DefaultUris(TvInfo tv, string? token) =>
    [
        SamsungProtocol.ChannelUri("wss", tv.Host, 8002, token),
        SamsungProtocol.ChannelUri("ws", tv.Host, 8001, null),
    ];

    private readonly record struct QueueItem(string? Message, bool IsMove, int Dx, int Dy);

    private void Enqueue(QueueItem item)
    {
        Channel<QueueItem>? channel;
        lock (_gate)
            channel = _channel;
        channel?.Writer.TryWrite(item);
    }

    /// <summary>Comando de controle: só envia se estiver conectado e nunca lança.</summary>
    private async Task SendCommandAsync(string message)
    {
        if (State != TvConnectionState.Connected)
            return;
        try
        {
            await SendAsync(message, default);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Samsung TV: falha ao enviar comando: {ex.Message}");
        }
    }

    private async Task SendAsync(string message, CancellationToken ct)
    {
        ClientWebSocket? ws;
        lock (_gate)
            ws = _ws;
        if (ws == null)
            throw new IOException("TV não conectada.");
        await SendTextAsync(ws, message, ct);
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

    /// <summary>Reserva do OpenUrl: POST do link no REST da TV (8001).</summary>
    private async Task OpenUrlByRestAsync(string url)
    {
        var host = _tv?.Host;
        if (string.IsNullOrEmpty(host))
            return;
        try
        {
            using var content = new StringContent(url, Encoding.UTF8, "text/plain");
            using var response = await _http.PostAsync(
                $"http://{host}:8001/api/v2/applications/{SamsungProtocol.BrowserAppId}", content);
            if (!response.IsSuccessStatusCode)
                Debug.WriteLine($"Samsung TV: REST do navegador respondeu {(int)response.StatusCode}.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Samsung TV: falha ao abrir o link pelo REST: {ex.Message}");
        }
    }

    /// <summary>Tenta cada endereço na ordem; lança se nenhum abrir.</summary>
    private async Task<ClientWebSocket> OpenChannelAsync(TvInfo tv, string? clientKey, CancellationToken ct)
    {
        var uris = _uris(tv, clientKey);
        Exception? last = null;
        foreach (var uri in uris)
        {
            try
            {
                return await OpenSocketAsync(uri, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Debug.WriteLine($"Samsung TV: {uri} falhou: {ex.Message}");
                last = ex;
            }
        }
        throw new IOException($"Não foi possível conectar na TV {tv.Host}.", last);
    }

    private static async Task<ClientWebSocket> OpenSocketAsync(Uri uri, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ConnectTimeout);
            await ws.ConnectAsync(uri, timeout.Token);
            return ws;
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }

    private async Task ReadLoopAsync(ClientWebSocket ws, int gen)
    {
        var buffer = new byte[8192];
        try
        {
            while (true)
            {
                var text = await ReceiveTextAsync(ws, buffer, CancellationToken.None);
                if (text == null)
                    break;
                DispatchMessage(text);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Samsung TV: leitura encerrada: {ex.Message}");
        }
        await OnSocketLostAsync(gen);
    }

    /// <summary>Envia a fila de teclas e ponteiro. Movimentos seguidos são somados e enviados no máximo a cada <see cref="MoveInterval"/>.</summary>
    private async Task SendLoopAsync(ClientWebSocket ws, ChannelReader<QueueItem> reader, int gen)
    {
        try
        {
            while (await reader.WaitToReadAsync())
            {
                var hasMove = false;
                var dx = 0;
                var dy = 0;
                while (reader.TryRead(out var item))
                {
                    if (item.IsMove)
                    {
                        hasMove = true;
                        dx += item.Dx;
                        dy += item.Dy;
                        continue;
                    }

                    if (hasMove)
                    {
                        await SendMoveAsync(ws, dx, dy);
                        hasMove = false;
                        dx = 0;
                        dy = 0;
                    }
                    await SendTextAsync(ws, item.Message!, CancellationToken.None);
                }

                if (hasMove)
                    await SendMoveAsync(ws, dx, dy);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Samsung TV: falha ao enviar à fila: {ex.Message}");
            await OnSocketLostAsync(gen);
        }
    }

    private async Task SendMoveAsync(ClientWebSocket ws, int dx, int dy)
    {
        var time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await SendTextAsync(ws, SamsungProtocol.BuildMove(dx, dy, time), CancellationToken.None);
        await Task.Delay(MoveInterval);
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
            switch (SamsungProtocol.GetString(root, "event"))
            {
                case "ms.channel.connect":
                {
                    TaskCompletionSource<string?>? tcs;
                    lock (_gate)
                        tcs = _connectTcs;
                    tcs?.TrySetResult(SamsungProtocol.ParseToken(root));
                    break;
                }
                case "ms.channel.unauthorized":
                {
                    TaskCompletionSource<string?>? tcs;
                    lock (_gate)
                        tcs = _connectTcs;
                    tcs?.TrySetException(new InvalidOperationException("A TV recusou a conexão"));
                    break;
                }
                case "ms.channel.timeOut":
                {
                    TaskCompletionSource<string?>? tcs;
                    lock (_gate)
                        tcs = _connectTcs;
                    tcs?.TrySetException(new InvalidOperationException("A TV não respondeu a tempo (tempo esgotado no pedido de conexão)"));
                    break;
                }
                case "ed.installedApp.get":
                {
                    TaskCompletionSource<IReadOnlyList<TvApp>>? tcs;
                    lock (_gate)
                        tcs = _appsTcs;
                    tcs?.TrySetResult(SamsungProtocol.ParseInstalledApps(root));
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Samsung TV: mensagem inválida: {ex.Message}");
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
        Debug.WriteLine("Samsung TV: conexão perdida.");
        await TeardownAsync(graceful: false);
    }

    private async Task TeardownAsync(bool graceful)
    {
        ClientWebSocket? ws;
        Channel<QueueItem>? channel;
        TaskCompletionSource<string?>? connectTcs;
        TaskCompletionSource<IReadOnlyList<TvApp>>? appsTcs;
        lock (_gate)
        {
            ws = _ws;
            channel = _channel;
            connectTcs = _connectTcs;
            appsTcs = _appsTcs;
            _ws = null;
            _channel = null;
            _connectTcs = null;
            _appsTcs = null;
        }

        channel?.Writer.TryComplete();

        if (graceful)
            await CloseQuietlyAsync(ws);
        ws?.Dispose();

        connectTcs?.TrySetException(new IOException("Conexão com a TV encerrada."));
        appsTcs?.TrySetException(new IOException("Conexão com a TV encerrada."));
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
            Debug.WriteLine($"Samsung TV: fechamento encerrado sem aviso: {ex.Message}");
        }
    }

    private void SetState(TvConnectionState state)
    {
        if (_state == state)
            return;
        _state = state;
        StateChanged?.Invoke(state);
    }
}
