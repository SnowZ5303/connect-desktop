// Dono: g04. Assinaturas públicas FIXAS (escritas pelo main). Só o g04 preenche os corpos.
using System.Net;
using System.Net.Sockets;
using Avalonia.Threading;
using ConnectDesktop.Core.Cast;
using ConnectDesktop.Core.Layout;
using ConnectDesktop.Core.Platform;
using ConnectDesktop.Core.Settings;
using ConnectDesktop.Core.Tv;

namespace ConnectDesktop.App.Services;

/// <summary>
/// Liga a interface à TV LG webOS: descoberta, conexão/pareamento, comandos e a sessão de mouse pela borda.
/// Os eventos são sempre disparados na thread da UI (Dispatcher.UIThread.Post).
/// Nenhum método público lança: erros vão para o Log e para <see cref="ErrorText"/> + <see cref="Changed"/>.
/// </summary>
public sealed class TvController
{
    private static readonly TimeSpan ReconnectInterval = TimeSpan.FromSeconds(15);

    private readonly AppSettings _settings;
    private readonly Action _saveSettings;
    private readonly ITvDiscovery _discovery = new TvDiscovery();
    private readonly DispatcherTimer _reconnectTimer;

    private IPlatform? _platform;
    private ILgTvClient? _client;
    private Action<TvConnectionState>? _clientStateHandler;
    private ITvEdgeSession? _edgeSession;
    private IInputCapture? _edgeCapture;
    private IReadOnlyList<TvInfo> _foundTvs = Array.Empty<TvInfo>();
    private bool _isScanning;
    private string? _errorText;
    private bool _connecting;
    // true após o usuário desconectar: o timer não reconecta até ele conectar de novo.
    private bool _manualDisconnect;

    public TvController(AppSettings settings, Action saveSettings)
    {
        _settings = settings;
        _saveSettings = saveSettings;

        _reconnectTimer = new DispatcherTimer { Interval = ReconnectInterval };
        _reconnectTimer.Tick += (_, _) => _ = ReconnectSavedAsync();
    }

    /// <summary>Chamado pelo AppController.Start depois de criar a plataforma. Reconecta sozinho à TV salva (Settings.TvHost + TvClientKey).</summary>
    public void Start(IPlatform platform)
    {
        if (_client is not null)
            return;

        _platform = platform;
        var client = new LgTvClient();
        _clientStateHandler = _ => Dispatcher.UIThread.Post(() => OnClientStateChanged());
        client.StateChanged += _clientStateHandler;
        _client = client;

        _reconnectTimer.Start();
        _ = ReconnectSavedAsync();
        RaiseChanged();
    }

    public async Task ShutdownAsync()
    {
        await StopCastAsync();
        _reconnectTimer.Stop();
        DisposeEdgeSession();

        var client = _client;
        _client = null;
        if (client is null)
            return;

        if (_clientStateHandler is not null)
            client.StateChanged -= _clientStateHandler;
        _clientStateHandler = null;

        try
        {
            await client.DisconnectAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao desconectar a TV.", ex);
        }

        try
        {
            await client.DisposeAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao encerrar o cliente da TV.", ex);
        }
    }

    /// <summary>Consultada antes de o mouse entrar na TV (o AppController põe: false se o mouse estiver no PC secundário).</summary>
    public Func<bool>? CanEnter { get; set; }

    /// <summary>Lado do PC secundário (para validar TvSide). Atualizado pelo AppController.</summary>
    public ScreenSide SecondarySide { get; set; }

    public TvConnectionState State => _client?.State ?? TvConnectionState.Disconnected;

    /// <summary>TV salva/atual (null = nenhuma).</summary>
    public TvInfo? CurrentTv => _client?.Tv ?? SavedTv();

    /// <summary>Resultado da última varredura.</summary>
    public IReadOnlyList<TvInfo> FoundTvs => _foundTvs;

    public bool IsScanning => _isScanning;

    /// <summary>Último erro legível (já traduzido por Loc) ou null.</summary>
    public string? ErrorText => _errorText;

    public bool IsOnTv => _edgeSession?.IsOnTv ?? false;

    public bool EdgeEnabled => _settings.TvEdgeEnabled;

    public ScreenSide EdgeSide => _settings.TvSide;

    /// <summary>Qualquer mudança de estado (conexão, lista, erro, borda).</summary>
    public event Action? Changed;

    public async Task ScanAsync()
    {
        _isScanning = true;
        RaiseChanged();

        IReadOnlyList<TvInfo> found = Array.Empty<TvInfo>();
        try
        {
            found = await _discovery.ScanAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao procurar TVs na rede.", ex);
        }

        _foundTvs = found;
        _isScanning = false;
        RaiseChanged();
    }

    /// <summary>Testa o IP; se responder, conecta (salvando TvHost/TvName e a client-key ao registrar).</summary>
    public async Task ConnectToAddressAsync(string host)
    {
        _manualDisconnect = false;
        TvInfo? tv = null;
        try
        {
            tv = await _discovery.ProbeAsync(host);
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao testar o endereço da TV.", ex);
        }

        if (tv is null)
        {
            _errorText = Loc.Instance.Format("tv.err.not_found", host);
            RaiseChanged();
            return;
        }

        await ConnectAsync(tv);
    }

    public async Task ConnectAsync(TvInfo tv)
    {
        var client = _client;
        // Já conectando (manual ou pelo timer): ignora a nova chamada.
        if (client is null || _connecting)
            return;

        _manualDisconnect = false;
        _errorText = null;
        _connecting = true;
        RaiseChanged();

        // A chave salva só vale para a mesma TV; outra TV pede pareamento de novo.
        var savedKey = _settings.TvHost == tv.Host ? _settings.TvClientKey : null;
        try
        {
            var newKey = await client.ConnectAsync(tv, string.IsNullOrEmpty(savedKey) ? null : savedKey);
            _settings.TvHost = tv.Host;
            _settings.TvName = tv.Name;
            _settings.TvClientKey = newKey;
            _saveSettings();
            _errorText = null;
        }
        catch (Exception ex)
        {
            Log.Error($"Falha ao conectar à TV {tv.Host}.", ex);
            _errorText = ex.Message.Contains("rejected", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("403")
                ? Loc.Instance["tv.err.rejected"]
                : Loc.Instance.Format("tv.err.connect", ex.Message);
        }
        finally
        {
            _connecting = false;
        }

        EnsureEdgeSession();
        RaiseChanged();
    }

    public async Task DisconnectAsync()
    {
        await StopCastAsync();
        _manualDisconnect = true;
        var client = _client;
        DisposeEdgeSession();

        if (client is not null)
        {
            try
            {
                await client.DisconnectAsync();
            }
            catch (Exception ex)
            {
                Log.Error("Falha ao desconectar a TV.", ex);
            }
        }

        RaiseChanged();
    }

    /// <summary>Desconecta e apaga TvHost/TvName/TvClientKey.</summary>
    public async Task ForgetAsync()
    {
        await StopCastAsync();
        await DisconnectAsync();

        _settings.TvHost = "";
        _settings.TvName = "";
        _settings.TvClientKey = "";
        _saveSettings();
        _errorText = null;
        RaiseChanged();
    }

    /// <summary>Retorna false (e não muda nada) se <paramref name="side"/> == SecondarySide.</summary>
    public bool SetEdge(bool enabled, ScreenSide side)
    {
        if (side == SecondarySide)
        {
            _errorText = Loc.Instance["tv.err.side_conflict"];
            RaiseChanged();
            return false;
        }

        _settings.TvEdgeEnabled = enabled;
        _settings.TvSide = side;
        _saveSettings();

        // Recria a sessão da borda com o novo estado e lado (o lado é fixado ao criar a sessão).
        DisposeEdgeSession();
        _errorText = null;
        EnsureEdgeSession();
        RaiseChanged();
        return true;
    }

    /// <summary>O cliente da TV para os comandos da página (null antes de Start).</summary>
    public ILgTvClient? Client => _client;

    // ---------------- Transmissão da tela do PC para a TV ----------------

    /// <summary>Porta preferida do servidor de transmissão (se estiver ocupada, usa uma porta livre).</summary>
    private const int CastPort = 8765;

    private IScreenCastServer? _castServer;
    private IVideoSource? _castSource;
    private CastStats? _lastCastStats;

    /// <summary>true enquanto a tela do PC está sendo transmitida para a TV.</summary>
    public bool IsCasting => _castServer is not null;

    /// <summary>Última estatística recebida da página da TV (null sem transmissão ou sem espectador).</summary>
    public CastStats? LastCastStats => _lastCastStats;

    /// <summary>Codificador em uso (ex.: "h264_nvenc"), ou null antes do primeiro espectador.</summary>
    public string? CastEncoder
    {
        get
        {
            var name = _castSource?.EncoderName;
            return string.IsNullOrEmpty(name) ? null : name;
        }
    }

    /// <summary>true se o FFmpeg for encontrado (sem ele não há transmissão).</summary>
    public bool FfmpegAvailable => FfmpegLocator.Find() != null;

    /// <summary>Qualidade da transmissão (vem de AppSettings.CastPreset).</summary>
    public CastPreset CastPreset => CastPreset.ById(_settings.CastPreset);

    /// <summary>Grava a qualidade ("1080p60", "720p60" ou "1080p30"). Vale na próxima transmissão. Nunca lança.</summary>
    public void SetCastPreset(string id)
    {
        try
        {
            _settings.CastPreset = CastPreset.ById(id).Id;
            _saveSettings();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao salvar a qualidade da transmissão.", ex);
        }
        RaiseChanged();
    }

    /// <summary>
    /// Liga o servidor de transmissão e manda a TV abrir a página do player no navegador.
    /// Exige a TV conectada. Nunca lança: erros vão para <see cref="ErrorText"/> + <see cref="Changed"/>.
    /// </summary>
    public async Task StartCastAsync()
    {
        var client = _client;
        if (client is null || client.State != TvConnectionState.Connected)
        {
            _errorText = Loc.Instance["tv.cast.err.notConnected"];
            RaiseChanged();
            return;
        }

        if (IsCasting)
            return;

        IScreenCastServer? server = null;
        try
        {
            var preset = CastPreset;
            var tvAddress = IPAddress.Parse(client.Tv?.Host ?? _settings.TvHost);

            server = new ScreenCastServer();
            try
            {
                await server.StartAsync(CastPort, preset, CreateCastSource, tvAddress);
            }
            catch (Exception ex)
            {
                // Porta 8765 ocupada: tenta de novo com uma porta livre automática.
                Log.Error($"Porta {CastPort} indisponível para a transmissão; usando uma porta livre.", ex);
                await StopCastServerAsync(server);
                server = new ScreenCastServer();
                await server.StartAsync(0, preset, CreateCastSource, tvAddress);
            }

            var started = server;
            started.StatsReceived += stats => Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_castServer, started))
                    return;
                _lastCastStats = stats;
                RaiseChanged();
            });
            started.ViewerChanged += hasViewer => Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_castServer, started))
                    return;
                if (!hasViewer)
                    _lastCastStats = null;
                RaiseChanged();
            });
            started.Error += message => Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_castServer, started))
                    return;
                _errorText = Loc.Instance.Format("tv.cast.err.source", message);
                RaiseChanged();
            });

            _castServer = started;
            _errorText = null;

            var localIp = LocalAddressTowards(tvAddress);
            await client.OpenUrlAsync($"http://{localIp}:{started.Port}/?t={DateTime.UtcNow.Ticks}");
            RaiseChanged();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao iniciar a transmissão da tela.", ex);
            _castServer = null;
            _castSource = null;
            _lastCastStats = null;
            if (server is not null)
                await StopCastServerAsync(server);
            _errorText = Loc.Instance.Format("tv.cast.err.source", ex.Message);
            RaiseChanged();
        }
    }

    /// <summary>Para a transmissão (a TV fica com "Transmissão encerrada" no navegador). Nunca lança.</summary>
    public async Task StopCastAsync()
    {
        var server = _castServer;
        _castServer = null;
        _castSource = null;
        _lastCastStats = null;
        if (server is null)
            return;

        await StopCastServerAsync(server);
        RaiseChanged();
    }

    // ---------------- Privados ----------------

    private TvInfo? SavedTv()
        => string.IsNullOrEmpty(_settings.TvHost) ? null : new TvInfo(_settings.TvHost, _settings.TvName);

    /// <summary>Tenta reconectar à TV salva (com a chave salva), em silêncio: não mexe em ErrorText.</summary>
    private async Task ReconnectSavedAsync()
    {
        var client = _client;
        if (client is null || _connecting || _manualDisconnect)
            return;

        var host = _settings.TvHost;
        var key = _settings.TvClientKey;
        if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(key))
            return;
        if (client.State != TvConnectionState.Disconnected)
            return;

        _connecting = true;
        try
        {
            var name = string.IsNullOrEmpty(_settings.TvName) ? host : _settings.TvName;
            var newKey = await client.ConnectAsync(new TvInfo(host, name), key);
            if (!string.IsNullOrEmpty(newKey) && newKey != _settings.TvClientKey)
            {
                _settings.TvClientKey = newKey;
                _saveSettings();
            }
            Log.Info($"Conectado à TV {host}.");
        }
        catch (Exception ex)
        {
            Log.Error($"Falha ao reconectar à TV {host}.", ex);
        }
        finally
        {
            _connecting = false;
        }

        EnsureEdgeSession();
        RaiseChanged();
    }

    private void OnClientStateChanged()
    {
        EnsureEdgeSession();
        RaiseChanged();
    }

    /// <summary>Cria a sessão da borda quando conectado e ligado; descarta quando desconectado ou desligado.</summary>
    private void EnsureEdgeSession()
    {
        var client = _client;
        var wanted = _settings.TvEdgeEnabled
                     && client is not null
                     && client.State == TvConnectionState.Connected;
        if (!wanted)
        {
            DisposeEdgeSession();
            return;
        }

        if (_edgeSession is not null || _platform is null || client is null)
            return;

        IInputCapture? capture = null;
        ITvEdgeSession? session = null;
        try
        {
            capture = _platform.CreateCapture();
            session = new TvEdgeSession(capture, _platform.Screen, client, _settings.TvSide);
            session.CanEnter = () => CanEnter?.Invoke() ?? true;
            session.OnTvChanged += _ => RaiseChanged();
            session.Start();

            _edgeSession = session;
            _edgeCapture = capture;
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao iniciar a borda da TV.", ex);
            _errorText = ex.Message;
            DisposeSafely(session, "Falha ao liberar a sessão da borda da TV.");
            DisposeSafely(capture, "Falha ao liberar a captura da borda da TV.");
        }
    }

    private void DisposeEdgeSession()
    {
        var session = _edgeSession;
        var capture = _edgeCapture;
        _edgeSession = null;
        _edgeCapture = null;

        DisposeSafely(session, "Falha ao encerrar a sessão da borda da TV.");
        DisposeSafely(capture, "Falha ao liberar a captura da borda da TV.");
    }

    private static void DisposeSafely(IDisposable? disposable, string message)
    {
        try
        {
            disposable?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error(message, ex);
        }
    }

    /// <summary>Fonte de vídeo de um espectador (o servidor chama a fábrica a cada "/ws").</summary>
    private IVideoSource CreateCastSource()
    {
        var source = new FfmpegVideoSource();
        _castSource = source;
        return source;
    }

    /// <summary>IP deste PC na rota até a TV (UDP "connect" não envia pacotes; só escolhe a interface).</summary>
    private static string LocalAddressTowards(IPAddress tvAddress)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect(tvAddress, 9);
        var local = socket.LocalEndPoint as IPEndPoint
                    ?? throw new InvalidOperationException("Não foi possível descobrir o endereço deste PC na rede.");
        return local.Address.ToString();
    }

    /// <summary>Para e descarta um servidor de transmissão sem deixar a exceção escapar.</summary>
    private static async Task StopCastServerAsync(IScreenCastServer server)
    {
        try
        {
            await server.StopAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao parar a transmissão.", ex);
        }

        try
        {
            await server.DisposeAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao encerrar o servidor de transmissão.", ex);
        }
    }

    /// <summary>Dispara Changed na thread da UI.</summary>
    private void RaiseChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
            Changed?.Invoke();
        else
            Dispatcher.UIThread.Post(() => Changed?.Invoke());
    }
}
