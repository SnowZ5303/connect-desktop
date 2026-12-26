// Dono: g04. Assinaturas públicas FIXAS (escritas pelo main). Só o g04 preenche os corpos.
using System.Net;
using System.Net.Sockets;
using Avalonia.Threading;
using ConnectDesktop.Core.Cast;
using ConnectDesktop.Core.Layout;
using ConnectDesktop.Core.Platform;
using ConnectDesktop.Core.Settings;
using ConnectDesktop.Core.Tv;
using ConnectDesktop.Core.Tv.AndroidTv;
using ConnectDesktop.Core.Tv.Samsung;
using ConnectDesktop.Core.Tv.WebOsApp;

namespace ConnectDesktop.App.Services;

/// <summary>
/// Liga a interface às TVs (LG webOS, Samsung, Android TV e Roku): descoberta, conexão/pareamento, comandos e a sessão de mouse pela borda.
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
    private ITvClient? _client;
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

        // Migração: a TV LG da versão anterior (TvHost/TvName/TvClientKey) vira a primeira TV salva, ativa.
        if (_settings.Tvs.Count == 0 && !string.IsNullOrEmpty(_settings.TvHost))
        {
            _settings.Tvs.Add(new SavedTv
            {
                Host = _settings.TvHost,
                Name = _settings.TvName,
                Brand = TvBrand.LgWebOs,
                Credential = _settings.TvClientKey
            });
            _settings.ActiveTvHost = _settings.TvHost;
            _saveSettings();
        }
        SyncLegacy();

        _reconnectTimer = new DispatcherTimer { Interval = ReconnectInterval };
        _reconnectTimer.Tick += (_, _) => _ = ReconnectSavedAsync();
    }

    /// <summary>Chamado pelo AppController.Start depois de criar a plataforma. Reconecta sozinho à TV ativa (com a credencial salva).</summary>
    public void Start(IPlatform platform)
    {
        if (_client is not null)
            return;

        _platform = platform;
        if (!ReplaceClient(ActiveBrand(), out var failure))
            _errorText = Loc.Instance.Format("tv.err.connect", failure ?? string.Empty);

        _reconnectTimer.Start();
        _ = ReconnectSavedAsync();
        RaiseChanged();
    }

    public async Task ShutdownAsync()
    {
        await StopCastAsync();
        await StopWarmupAsync();
        CancelWarmupAppInstall();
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

    /// <summary>TV atual (null = nenhuma).</summary>
    public TvInfo? CurrentTv => _client?.Tv ?? ActiveInfo();

    /// <summary>TVs salvas (qualquer marca), em ordem de cadastro.</summary>
    public IReadOnlyList<SavedTv> SavedTvs => _settings.Tvs.ToList();

    /// <summary>Host da TV ativa ("" = nenhuma).</summary>
    public string ActiveTvHost => _settings.ActiveTvHost;

    /// <summary>Capacidades da TV atual (None sem cliente).</summary>
    public TvCapabilities Capabilities => _client?.Capabilities ?? TvCapabilities.None;

    /// <summary>true quando a Android TV pede o código mostrado na tela da TV (chame SubmitPairingCodeAsync).</summary>
    public bool NeedsPairingCode { get; private set; }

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

    /// <summary>
    /// Cria o cliente da marca indicada (sem conectar). Não lança (o tratamento de NotSupportedException em
    /// ReplaceClient fica para marcas futuras).
    /// </summary>
    public static ITvClient CreateClient(TvBrand brand)
    {
        switch (brand)
        {
            case TvBrand.SamsungTizen:
                return new SamsungTvClient();
            case TvBrand.AndroidTv:
                return new AndroidTvClient();
            case TvBrand.Roku:
                return new RokuTvClient();
            default:
                return new LgTvClient();
        }
    }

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

    /// <summary>Testa o IP (detecta a marca); se responder, conecta (salvando a TV e a credencial ao registrar).</summary>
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
            _errorText = Loc.Instance.Format("tv.err.noTvFound", host);
            RaiseChanged();
            return;
        }

        await ConnectAsync(tv);
    }

    public async Task ConnectAsync(TvInfo tv)
    {
        if (_platform is null || _connecting)
            return;

        _manualDisconnect = false;
        _errorText = null;
        _connecting = true;
        RaiseChanged();

        try
        {
            var client = _client;
            if (client is null || client.Brand != tv.Brand)
            {
                if (!ReplaceClient(tv.Brand, out var failure))
                {
                    _errorText = Loc.Instance.Format("tv.err.connect", failure ?? string.Empty);
                    RaiseChanged();
                    return;
                }
                client = _client;
            }
            if (client is null)
                return;

            // A credencial salva só vale para a mesma TV e a mesma marca; outra TV pede pareamento de novo.
            var saved = FindSaved(tv.Host);
            var savedKey = saved is not null && saved.Brand == tv.Brand && !string.IsNullOrEmpty(saved.Credential)
                ? saved.Credential
                : null;

            string newKey;
            try
            {
                newKey = await client.ConnectAsync(tv, savedKey);
            }
            catch (Exception ex) when (savedKey is not null && tv.Brand == TvBrand.AndroidTv && IsTlsOrRefusal(ex))
            {
                // Credencial antiga recusada pela Android TV: apaga e pareia de novo uma vez.
                Log.Error($"Credencial da TV {tv.Host} recusada; pareando de novo.", ex);
                ClearCredential(tv.Host);
                newKey = await client.ConnectAsync(tv, null);
            }

            SaveConnected(tv, newKey);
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

    /// <summary>Android TV: envia o código de 6 caracteres mostrado na TV. false (e ErrorText tv.err.badCode) se estiver errado. Nunca lança.</summary>
    public async Task<bool> SubmitPairingCodeAsync(string code)
    {
        var client = _client;
        if (client is null)
            return false;

        bool ok;
        string? failure = null;
        try
        {
            ok = await client.SubmitPairingCodeAsync(code);
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao enviar o código de pareamento da TV.", ex);
            ok = false;
            failure = ex.Message;
        }

        if (ok)
            _errorText = null;
        else if (failure is not null)
            _errorText = Loc.Instance.Format("tv.err.connect", failure);
        else
            _errorText = Loc.Instance["tv.err.badCode"];
        RaiseChanged();
        return ok;
    }

    public async Task DisconnectAsync()
    {
        await StopCastAsync();
        await StopWarmupAsync();
        CancelWarmupAppInstall();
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

    /// <summary>Conecta à TV salva com esse host (desconecta a atual antes). Nunca lança.</summary>
    public async Task SwitchToAsync(string host)
    {
        var saved = FindSaved(host);
        if (saved is null || _platform is null || _connecting)
            return;

        // Impede que o timer de reconexão entre durante a troca (o ConnectAsync volta a liberar).
        _manualDisconnect = true;
        try
        {
            await StopCastAsync();
            await StopWarmupAsync();
            CancelWarmupAppInstall();
            if (!ReplaceClient(saved.Brand, out var failure))
            {
                _errorText = Loc.Instance.Format("tv.err.connect", failure ?? string.Empty);
                _manualDisconnect = false;
                RaiseChanged();
                return;
            }
            _settings.ActiveTvHost = saved.Host;
            SyncLegacy();
            _saveSettings();
            _errorText = null;
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao trocar de TV.", ex);
        }
        RaiseChanged();

        var name = string.IsNullOrEmpty(saved.Name) ? saved.Host : saved.Name;
        await ConnectAsync(new TvInfo(saved.Host, name, saved.Brand));
    }

    /// <summary>Esquece a TV ativa (igual a ForgetAsync(ActiveTvHost)).</summary>
    public Task ForgetAsync() => ForgetAsync(_settings.ActiveTvHost);

    /// <summary>Desconecta (se for a ativa) e apaga a TV salva com esse host. Se era a ativa, nenhuma fica ativa. Nunca lança.</summary>
    public async Task ForgetAsync(string host)
    {
        try
        {
            var wasActive = !string.IsNullOrEmpty(host) && host == _settings.ActiveTvHost;
            var saved = FindSaved(host);
            if (saved is null && !wasActive)
                return;

            await StopCastAsync();
            await StopWarmupAsync();
            CancelWarmupAppInstall();
            if (saved is not null)
                _settings.Tvs.Remove(saved);

            if (wasActive)
            {
                _settings.ActiveTvHost = string.Empty;
                // Cliente novo (sem a TV antiga): o anterior é desconectado em segundo plano.
                if (_client is not null)
                    ReplaceClient(_client.Brand, out _);
            }

            SyncLegacy();
            _saveSettings();
            _errorText = null;
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao esquecer a TV.", ex);
        }
        RaiseChanged();
    }

    /// <summary>Retorna false (e não muda nada) se a TV não tem mouse (Pointer) ou se <paramref name="side"/> == SecondarySide.</summary>
    public bool SetEdge(bool enabled, ScreenSide side)
    {
        if (!Capabilities.HasFlag(TvCapabilities.Pointer))
            return false;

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
    public ITvClient? Client => _client;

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
    /// Exige a TV conectada e com CastScreen|OpenUrl. Nunca lança: erros vão para <see cref="ErrorText"/> + <see cref="Changed"/>.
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

        const TvCapabilities castCapabilities = TvCapabilities.CastScreen | TvCapabilities.OpenUrl;
        if (!client.Capabilities.HasFlag(castCapabilities))
        {
            _errorText = Loc.Instance["tv.cast.err.unsupported"];
            RaiseChanged();
            return;
        }

        if (IsCasting)
            return;

        // A tela não pode ser transmitida enquanto a TV está aquecendo.
        if (IsWarmingUp)
            await StopWarmupAsync();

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

    // ---------------- Aquecer a TV ----------------

    /// <summary>Porta preferida do servidor de aquecimento (se estiver ocupada, usa uma porta livre).</summary>
    private const int WarmupPort = 8767;

    private TvWarmupServer? _warmupServer;

    /// <summary>true enquanto a TV está sendo aquecida (a página clara está no ar).</summary>
    public bool IsWarmingUp => _warmupServer is not null;

    /// <summary>Tempo que falta para o aquecimento acabar (zero se parado).</summary>
    public TimeSpan WarmupRemaining => _warmupServer?.Remaining ?? TimeSpan.Zero;

    /// <summary>
    /// Manda a TV abrir uma página clara em tela cheia por 10, 20 ou 30 minutos (outro valor vira 10).
    /// Exige a TV conectada e com OpenUrl. Nunca lança: erros vão para <see cref="ErrorText"/> + <see cref="Changed"/>.
    /// </summary>
    public async Task StartWarmupAsync(int minutes)
    {
        var client = _client;
        if (client is null || client.State != TvConnectionState.Connected)
        {
            _errorText = Loc.Instance["tv.warm.err.notConnected"];
            RaiseChanged();
            return;
        }

        if (!client.Capabilities.HasFlag(TvCapabilities.OpenUrl))
        {
            _errorText = Loc.Instance["tv.warm.err.unsupported"];
            RaiseChanged();
            return;
        }

        if (IsWarmingUp)
            return;

        if (IsCasting)
            await StopCastAsync();

        var duration = TimeSpan.FromMinutes(minutes is 10 or 20 or 30 ? minutes : 10);
        TvWarmupServer? server = null;
        try
        {
            var tvAddress = IPAddress.Parse(client.Tv?.Host ?? _settings.TvHost);

            server = new TvWarmupServer();
            try
            {
                await server.StartAsync(WarmupPort, duration, tvAddress);
            }
            catch (Exception ex)
            {
                // Porta 8767 ocupada: tenta de novo com uma porta livre automática.
                Log.Error($"Porta {WarmupPort} indisponível para o aquecimento; usando uma porta livre.", ex);
                await StopWarmupServerAsync(server);
                server = new TvWarmupServer();
                await server.StartAsync(0, duration, tvAddress);
            }

            var started = server;
            // Acabou o tempo sozinho: o servidor atende mais 5 s e fecha por conta própria, então só zera a referência.
            started.Finished += () => Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_warmupServer, started))
                    return;
                _warmupServer = null;
                Log.Info("Aquecimento da TV terminou.");
                RaiseChanged();
            });

            _warmupServer = started;
            _errorText = null;

            var localIp = LocalAddressTowards(tvAddress);
            await client.OpenUrlAsync($"http://{localIp}:{started.Port}/?t={DateTime.UtcNow.Ticks}");
            Log.Info($"Aquecimento da TV iniciado: {duration.TotalMinutes:0} min, porta {started.Port}.");
            RaiseChanged();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao iniciar o aquecimento da TV.", ex);
            _warmupServer = null;
            if (server is not null)
                await StopWarmupServerAsync(server);
            _errorText = Loc.Instance.Format("tv.warm.err.start", ex.Message);
            RaiseChanged();
        }
    }

    /// <summary>Para o aquecimento (a página da TV fica preta em poucos segundos). Idempotente. Nunca lança.</summary>
    public async Task StopWarmupAsync()
    {
        var server = _warmupServer;
        _warmupServer = null;
        if (server is null)
            return;

        await StopWarmupServerAsync(server);
        Log.Info("Aquecimento da TV parado.");
        RaiseChanged();
    }

    // ---------------- App na própria TV (instalar pelo Modo Desenvolvedor) ----------------

    private readonly IWebOsInstaller _webOsInstaller = new WebOsInstaller();
    private CancellationTokenSource? _installCts;

    /// <summary>true enquanto o app de aquecimento está sendo instalado na TV LG.</summary>
    public bool IsInstallingApp => _installCts is not null;

    /// <summary>Etapa atual da instalação (null antes de começar ou se foi cancelada).</summary>
    public WebOsInstallStep? InstallStep { get; private set; }

    /// <summary>Texto do último resultado da instalação (já traduzido por Loc), ou null.</summary>
    public string? InstallMessage { get; private set; }

    /// <summary>true se o último resultado da instalação foi falha (InstallMessage traz o motivo).</summary>
    public bool InstallFailed { get; private set; }

    /// <summary>
    /// Instala o app de aquecimento na TV LG ativa, pelo Modo Desenvolvedor, com a Passphrase que a TV mostra.
    /// Não precisa estar conectada, só da TV salva. A passphrase não é salva nem logada. Ignora a chamada se já estiver instalando.
    /// Nunca lança: o resultado vai para <see cref="InstallMessage"/> + <see cref="Changed"/>.
    /// </summary>
    public async Task InstallWarmupAppAsync(string passphrase)
    {
        if (IsInstallingApp)
            return;

        var saved = ActiveSaved();
        if (saved is null || saved.Brand != TvBrand.LgWebOs || string.IsNullOrEmpty(saved.Host))
            return;

        var code = (passphrase ?? string.Empty).Trim();
        if (code.Length == 0)
        {
            SetInstallResult(Loc.Instance["tv.app.err.empty"], failed: true);
            RaiseChanged();
            return;
        }

        var cts = new CancellationTokenSource();
        _installCts = cts;
        InstallStep = null;
        InstallMessage = null;
        InstallFailed = false;
        RaiseChanged();

        var host = saved.Host;
        var progress = new Progress<WebOsInstallStep>(step => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_installCts, cts))
                return;
            InstallStep = step;
            RaiseChanged();
        }));

        try
        {
            // Montar o pacote é trabalho de CPU/IO: fica fora da thread da UI.
            var ipk = await Task.Run(() => WarmupTvApp.BuildIpk());
            cts.Token.ThrowIfCancellationRequested();

            await _webOsInstaller.InstallAsync(host, code, WarmupTvApp.AppId, ipk, progress, cts.Token);
            if (!ReferenceEquals(_installCts, cts))
                return;

            InstallStep = WebOsInstallStep.Done;
            SetInstallResult(Loc.Instance["tv.app.st.done"], failed: false);
            Log.Info("App de aquecimento instalado na TV LG.");
        }
        catch (OperationCanceledException)
        {
            // Cancelada por desconectar, trocar, esquecer ou fechar o app: o estado já foi limpo.
        }
        catch (WebOsInstallException ex)
        {
            // Só o tipo do erro vai para o log (nunca a passphrase).
            Log.Error($"Falha ao instalar o app na TV LG: {ex.Error}.");
            if (ReferenceEquals(_installCts, cts))
                SetInstallResult(InstallErrorText(ex.Error, ex.Message), failed: true);
        }
        catch (Exception ex)
        {
            Log.Error($"Falha inesperada ao instalar o app na TV LG: {ex.GetType().Name}.");
            if (ReferenceEquals(_installCts, cts))
                SetInstallResult(Loc.Instance.Format("tv.app.err.other", ex.Message), failed: true);
        }
        finally
        {
            if (ReferenceEquals(_installCts, cts))
                _installCts = null;
            cts.Dispose();
            RaiseChanged();
        }
    }

    /// <summary>Cancela a instalação em andamento e limpa o resultado. Idempotente. Nunca lança.</summary>
    private void CancelWarmupAppInstall()
    {
        var cts = _installCts;
        if (cts is null)
            return;

        _installCts = null;
        InstallStep = null;
        InstallMessage = null;
        InstallFailed = false;
        try
        {
            cts.Cancel();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao cancelar a instalação do app na TV.", ex);
        }
        RaiseChanged();
    }

    private void SetInstallResult(string text, bool failed)
    {
        InstallMessage = text;
        InstallFailed = failed;
    }

    /// <summary>Texto do erro da instalação: um para cada WebOsInstallError.</summary>
    private static string InstallErrorText(WebOsInstallError error, string message) => error switch
    {
        WebOsInstallError.KeyServerOff => Loc.Instance["tv.app.err.key"],
        WebOsInstallError.DevModeOff => Loc.Instance["tv.app.err.dev"],
        WebOsInstallError.WrongPassphrase => Loc.Instance["tv.app.err.pass"],
        WebOsInstallError.Unreachable => Loc.Instance["tv.app.err.net"],
        WebOsInstallError.InstallFailed => Loc.Instance.Format("tv.app.err.install", message),
        _ => Loc.Instance.Format("tv.app.err.other", message)
    };

    // ---------------- Privados ----------------

    /// <summary>TV salva com esse host (null se não houver ou se o host for vazio).</summary>
    private SavedTv? FindSaved(string host)
        => string.IsNullOrEmpty(host) ? null : _settings.Tvs.FirstOrDefault(t => t.Host == host);

    /// <summary>TV ativa salva (null = nenhuma).</summary>
    private SavedTv? ActiveSaved() => FindSaved(_settings.ActiveTvHost);

    private TvInfo? ActiveInfo()
    {
        var active = ActiveSaved();
        return active is null ? null : new TvInfo(active.Host, active.Name, active.Brand);
    }

    private TvBrand ActiveBrand() => ActiveSaved()?.Brand ?? TvBrand.LgWebOs;

    /// <summary>Mantém TvHost/TvName/TvClientKey (campos antigos) espelhando a TV ativa.</summary>
    private void SyncLegacy()
    {
        var active = ActiveSaved();
        _settings.TvHost = active?.Host ?? string.Empty;
        _settings.TvName = active?.Name ?? string.Empty;
        _settings.TvClientKey = active?.Credential ?? string.Empty;
    }

    /// <summary>Grava a TV conectada (cria ou atualiza a SavedTv), deixa-a ativa e salva.</summary>
    private void SaveConnected(TvInfo tv, string? key)
    {
        var saved = FindSaved(tv.Host);
        if (saved is null)
        {
            saved = new SavedTv { Host = tv.Host };
            _settings.Tvs.Add(saved);
        }
        saved.Name = tv.Name;
        saved.Brand = tv.Brand;
        saved.Credential = key ?? string.Empty;

        _settings.ActiveTvHost = tv.Host;
        SyncLegacy();
        _saveSettings();
    }

    private void ClearCredential(string host)
    {
        var saved = FindSaved(host);
        if (saved is null)
            return;
        saved.Credential = string.Empty;
        SyncLegacy();
        _saveSettings();
    }

    /// <summary>Erro de TLS (certificado) ou conexão recusada: sinal de que a credencial salva não serve mais.</summary>
    private static bool IsTlsOrRefusal(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is System.Security.Authentication.AuthenticationException)
                return true;
            if (e is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
                return true;
            // Com certificado desconhecido a TV pode só derrubar a conexão (reset) ou nunca ativar (cancelado).
            if (e is OperationCanceledException or IOException)
                return true;
            if (e.Message.Contains("TLS", StringComparison.OrdinalIgnoreCase)
                || e.Message.Contains("SSL", StringComparison.OrdinalIgnoreCase)
                || e.Message.Contains("refused", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>Tenta reconectar à TV ativa (com a credencial salva), em silêncio: não mexe em ErrorText.</summary>
    private async Task ReconnectSavedAsync()
    {
        if (_platform is null || _connecting || _manualDisconnect)
            return;

        var saved = ActiveSaved();
        // Roku não tem credencial (fica vazia); as outras marcas precisam de uma já pareada.
        if (saved is null || (string.IsNullOrEmpty(saved.Credential) && saved.Brand != TvBrand.Roku))
            return;

        var client = _client;
        if (client is null || client.Brand != saved.Brand)
        {
            if (!ReplaceClient(saved.Brand, out _))
                return;
            client = _client;
            if (client is null)
                return;
        }
        if (client.State != TvConnectionState.Disconnected)
            return;

        var host = saved.Host;
        var brand = saved.Brand;
        var key = saved.Credential;
        var name = string.IsNullOrEmpty(saved.Name) ? host : saved.Name;

        _connecting = true;
        try
        {
            var newKey = await client.ConnectAsync(new TvInfo(host, name, brand), key);
            var current = FindSaved(host);
            if (current is not null && !string.IsNullOrEmpty(newKey) && newKey != current.Credential)
            {
                current.Credential = newKey;
                SyncLegacy();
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

    /// <summary>
    /// Troca o cliente por um da marca indicada. Se a marca não tiver cliente (CreateClient lança NotSupportedException),
    /// retorna false com o motivo em <paramref name="failure"/> e mantém o cliente atual. O anterior é desconectado em segundo plano.
    /// </summary>
    private bool ReplaceClient(TvBrand brand, out string? failure)
    {
        failure = null;
        ITvClient client;
        try
        {
            client = CreateClient(brand);
        }
        catch (NotSupportedException ex)
        {
            Log.Error($"Marca de TV sem cliente: {brand}.", ex);
            failure = ex.Message;
            return false;
        }

        var old = _client;
        DisposeEdgeSession();
        if (old is not null && _clientStateHandler is not null)
            old.StateChanged -= _clientStateHandler;

        if (_clientStateHandler is null)
            _clientStateHandler = _ => Dispatcher.UIThread.Post(() => OnClientStateChanged());

        client.StateChanged += _clientStateHandler;
        _client = client;
        NeedsPairingCode = false;

        if (old is not null)
            _ = DisposeClientAsync(old);
        return true;
    }

    private static async Task DisposeClientAsync(ITvClient client)
    {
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

    private void OnClientStateChanged()
    {
        NeedsPairingCode = _client?.State == TvConnectionState.WaitingForCode;
        EnsureEdgeSession();
        RaiseChanged();
    }

    /// <summary>Cria a sessão da borda quando conectado com mouse (Pointer) e ligado; descarta quando desconectado ou desligado.</summary>
    private void EnsureEdgeSession()
    {
        var client = _client;
        var wanted = _settings.TvEdgeEnabled
                     && client is not null
                     && client.State == TvConnectionState.Connected
                     && client.Capabilities.HasFlag(TvCapabilities.Pointer);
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

    /// <summary>Para e descarta um servidor de aquecimento sem deixar a exceção escapar.</summary>
    private static async Task StopWarmupServerAsync(TvWarmupServer server)
    {
        try
        {
            await server.StopAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao parar o aquecimento da TV.", ex);
        }

        try
        {
            await server.DisposeAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao encerrar o servidor de aquecimento.", ex);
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
