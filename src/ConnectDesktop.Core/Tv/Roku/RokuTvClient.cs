// Dono: g17. Cliente da Roku TV pelo protocolo ECP (HTTP na porta 8060, sem pareamento).
using System.Diagnostics;
using System.Net;
using System.Threading.Channels;
using System.Xml.Linq;

namespace ConnectDesktop.Core.Tv;

public sealed class RokuTvClient : ITvClient
{
    private const string DefaultPort = "8060";
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(15);
    private const int MaxPingFailures = 3;
    private const int QueueCapacity = 256;
    private const string ForbiddenMessage = "O Roku bloqueou o controle pela rede. Na TV: Configurações > Sistema > Configurações avançadas > Controle por apps móveis > Acesso à rede: Ativado/Permissivo.";

    private readonly object _gate = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private readonly string? _fixedBaseUrl;
    private readonly Channel<string> _queue = Channel.CreateBounded<string>(new BoundedChannelOptions(QueueCapacity)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
    });
    private readonly CancellationTokenSource _closeCts = new();
    private readonly Task _worker;

    private volatile TvConnectionState _state = TvConnectionState.Disconnected;
    private TvInfo? _tv;
    private string? _baseUrl;

    // Estado da sessão atual; protegido por _gate.
    private int _gen;          // 0 = nenhuma sessão ativa
    private int _genCounter;
    private CancellationTokenSource? _session;

    private bool _disposed;

    /// <summary>Uso normal: a URL é http://{Host}:8060 da TV conectada.</summary>
    public RokuTvClient() : this(null)
    {
    }

    /// <summary>Usado pelos testes: aponta para um servidor HTTP próprio (ex.: http://127.0.0.1:porta).</summary>
    internal RokuTvClient(string? baseUrl)
    {
        _fixedBaseUrl = baseUrl;
        _worker = Task.Run(() => RunQueueAsync(_queue.Reader, _closeCts.Token));
    }

    public TvBrand Brand => TvBrand.Roku;
    public TvCapabilities Capabilities => TvCapabilities.Remote | TvCapabilities.Text | TvCapabilities.Apps | TvCapabilities.Power;

    /// <summary>A Roku não usa código de pareamento.</summary>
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
        _baseUrl = _fixedBaseUrl ?? $"http://{tv.Host}:{DefaultPort}";
        SetState(TvConnectionState.Connecting);

        int gen;
        lock (_gate)
            gen = ++_genCounter;

        try
        {
            using var response = await GetWithTimeoutAsync(_baseUrl + "/query/device-info", ConnectTimeout, ct);
            if (response.StatusCode == HttpStatusCode.Forbidden)
                throw new InvalidOperationException(ForbiddenMessage);
            if (!response.IsSuccessStatusCode)
                throw new IOException($"A Roku {tv.Host} respondeu {(int)response.StatusCode}.");
        }
        catch (Exception ex)
        {
            SetState(TvConnectionState.Disconnected);
            if (ex is InvalidOperationException || (ex is OperationCanceledException && ct.IsCancellationRequested))
                throw;
            throw new IOException($"Não foi possível conectar na Roku {tv.Host}.", ex);
        }

        var session = new CancellationTokenSource();
        lock (_gate)
        {
            _gen = gen;
            _session = session;
        }
        _ = Task.Run(() => PingLoopAsync(gen, session.Token));

        SetState(TvConnectionState.Connected);
        return string.Empty;
    }

    public Task DisconnectAsync()
    {
        CancellationTokenSource? session;
        lock (_gate)
        {
            _gen = 0;
            session = _session;
            _session = null;
        }
        EndSession(session);
        DrainQueue();
        SetState(TvConnectionState.Disconnected);
        return Task.CompletedTask;
    }

    /// <summary>Cancela e descarta o CTS da sessão (o ping para).</summary>
    private static void EndSession(CancellationTokenSource? session)
    {
        if (session == null)
            return;
        session.Cancel();
        session.Dispose();
    }

    /// <summary>Esvazia a fila: comandos antigos não saem depois de uma nova conexão.</summary>
    private void DrainQueue()
    {
        while (_queue.Reader.TryRead(out _))
        {
        }
    }

    // ---- comandos ----

    public Task VolumeUpAsync()
    {
        Enqueue("/keypress/VolumeUp");
        return Task.CompletedTask;
    }

    public Task VolumeDownAsync()
    {
        Enqueue("/keypress/VolumeDown");
        return Task.CompletedTask;
    }

    /// <summary>A Roku só tem a tecla de mudo (alterna); o valor de <paramref name="mute"/> não é usado.</summary>
    public Task SetMuteAsync(bool mute)
    {
        Enqueue("/keypress/VolumeMute");
        return Task.CompletedTask;
    }

    public Task ChannelUpAsync()
    {
        Enqueue("/keypress/ChannelUp");
        return Task.CompletedTask;
    }

    public Task ChannelDownAsync()
    {
        Enqueue("/keypress/ChannelDown");
        return Task.CompletedTask;
    }

    public Task TurnOffAsync()
    {
        Enqueue("/keypress/PowerOff");
        return Task.CompletedTask;
    }

    /// <summary>Não suportado pela Roku: não faz nada.</summary>
    public Task OpenUrlAsync(string url) => Task.CompletedTask;

    public Task LaunchAppAsync(string appId)
    {
        Enqueue("/launch/" + Uri.EscapeDataString(appId));
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<TvApp>> ListAppsAsync()
    {
        if (State != TvConnectionState.Connected || _baseUrl == null)
            return Array.Empty<TvApp>();
        try
        {
            using var response = await GetWithTimeoutAsync(_baseUrl + "/query/apps", RequestTimeout, default);
            response.EnsureSuccessStatusCode();
            var xml = await response.Content.ReadAsStringAsync();
            return ParseApps(xml);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Roku: falha ao listar apps: {ex.Message}");
            return Array.Empty<TvApp>();
        }
    }

    public Task InsertTextAsync(string text)
    {
        if (string.IsNullOrEmpty(text))
            return Task.CompletedTask;
        foreach (var rune in text.EnumerateRunes())
            Enqueue("/keypress/Lit_" + Uri.EscapeDataString(rune.ToString()));
        return Task.CompletedTask;
    }

    public Task SendEnterAsync()
    {
        Enqueue("/keypress/Enter");
        return Task.CompletedTask;
    }

    public Task DeleteCharactersAsync(int count)
    {
        for (var i = 0; i < count; i++)
            Enqueue("/keypress/Backspace");
        return Task.CompletedTask;
    }

    /// <summary>Não suportado pela Roku: não faz nada.</summary>
    public Task ShowToastAsync(string message) => Task.CompletedTask;

    /// <summary>Não suportado pela Roku: devolve null.</summary>
    public Task<byte[]?> CaptureScreenAsync(CancellationToken ct = default) => Task.FromResult<byte[]?>(null);

    // ---- ponteiro (traduzido para teclas do controle) ----

    public void PointerMove(int dx, int dy)
    {
        // A Roku não tem ponteiro: o movimento é ignorado.
    }

    public void PointerClick() => Enqueue("/keypress/Select");

    public void PointerScroll(int dx, int dy)
    {
        if (dy > 0)
            Enqueue("/keypress/Up");
        else if (dy < 0)
            Enqueue("/keypress/Down");
    }

    public void Button(TvButton button)
    {
        var key = KeyName(button);
        if (key != null)
            Enqueue("/keypress/" + key);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        await DisconnectAsync();
        _queue.Writer.TryComplete();
        _closeCts.Cancel();
        try
        {
            await _worker;
        }
        catch (OperationCanceledException)
        {
            // Fila encerrada pelo cancelamento acima.
        }
        _http.Dispose();
        _closeCts.Dispose();
    }

    // ---- internos ----

    /// <summary>Enfileira um POST (só com a TV conectada). Não bloqueia quem chama.</summary>
    private void Enqueue(string path)
    {
        if (State != TvConnectionState.Connected)
            return;
        _queue.Writer.TryWrite(path);
    }

    /// <summary>Envia os POSTs da fila, um por vez e na ordem em que chegaram.</summary>
    private async Task RunQueueAsync(ChannelReader<string> reader, CancellationToken ct)
    {
        try
        {
            await foreach (var path in reader.ReadAllAsync(ct))
            {
                var baseUrl = _baseUrl;
                if (State != TvConnectionState.Connected || baseUrl == null)
                    continue;
                try
                {
                    using var response = await _http.PostAsync(baseUrl + path, null, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Roku: falha em {path}: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Encerramento do cliente.
        }
    }

    /// <summary>Um ping a cada 15 s; 3 falhas seguidas derrubam a conexão.</summary>
    private async Task PingLoopAsync(int gen, CancellationToken ct)
    {
        var failures = 0;
        try
        {
            while (true)
            {
                await Task.Delay(PingInterval, ct);
                if (await PingOnceAsync(ct))
                {
                    failures = 0;
                    continue;
                }
                if (++failures >= MaxPingFailures)
                {
                    OnConnectionLost(gen);
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Desconectado pelo usuário (o CTS da sessão foi cancelado e descartado).
        }
    }

    private async Task<bool> PingOnceAsync(CancellationToken ct)
    {
        try
        {
            using var response = await GetWithTimeoutAsync(_baseUrl + "/query/device-info", RequestTimeout, ct);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Roku: ping falhou: {ex.Message}");
            return false;
        }
    }

    private void OnConnectionLost(int gen)
    {
        CancellationTokenSource? session;
        lock (_gate)
        {
            if (_gen != gen)
                return;
            _gen = 0;
            session = _session;
            _session = null;
        }
        EndSession(session);
        DrainQueue();
        Debug.WriteLine("Roku: conexão perdida.");
        SetState(TvConnectionState.Disconnected);
    }

    private async Task<HttpResponseMessage> GetWithTimeoutAsync(string url, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        return await _http.GetAsync(url, timeoutCts.Token);
    }

    private void SetState(TvConnectionState state)
    {
        if (_state == state)
            return;
        _state = state;
        StateChanged?.Invoke(state);
    }

    /// <summary>Lista de apps do XML de /query/apps (&lt;app id="12"&gt;Netflix&lt;/app&gt;).</summary>
    internal static IReadOnlyList<TvApp> ParseApps(string xml)
    {
        try
        {
            var root = XDocument.Parse(xml).Root;
            if (root == null)
                return Array.Empty<TvApp>();
            return root.Elements("app")
                .Select(e => new TvApp((string?)e.Attribute("id") ?? string.Empty, e.Value.Trim()))
                .Where(a => a.Id.Length > 0)
                .ToList();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Roku: XML de apps inválido: {ex.Message}");
            return Array.Empty<TvApp>();
        }
    }

    /// <summary>Nome da tecla ECP para um botão, ou null se a Roku não tem essa tecla.</summary>
    private static string? KeyName(TvButton button) => button switch
    {
        TvButton.Up => "Up",
        TvButton.Down => "Down",
        TvButton.Left => "Left",
        TvButton.Right => "Right",
        TvButton.Enter => "Select",
        TvButton.Back => "Back",
        TvButton.Home => "Home",
        TvButton.Exit => "Home",
        TvButton.Menu => "Info",
        TvButton.Info => "Info",
        TvButton.VolumeUp => "VolumeUp",
        TvButton.VolumeDown => "VolumeDown",
        TvButton.Mute => "VolumeMute",
        TvButton.ChannelUp => "ChannelUp",
        TvButton.ChannelDown => "ChannelDown",
        TvButton.Play => "Play",
        TvButton.Pause => "Play",
        TvButton.Stop => "Play",
        TvButton.Rewind => "Rev",
        TvButton.FastForward => "Fwd",
        TvButton.D0 => "Lit_0",
        TvButton.D1 => "Lit_1",
        TvButton.D2 => "Lit_2",
        TvButton.D3 => "Lit_3",
        TvButton.D4 => "Lit_4",
        TvButton.D5 => "Lit_5",
        TvButton.D6 => "Lit_6",
        TvButton.D7 => "Lit_7",
        TvButton.D8 => "Lit_8",
        TvButton.D9 => "Lit_9",
        _ => null, // Cores: a Roku não tem.
    };
}
