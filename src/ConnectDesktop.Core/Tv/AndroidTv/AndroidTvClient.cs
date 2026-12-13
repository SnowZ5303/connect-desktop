// Dono: g15. Cliente da Android TV / Google TV pelo protocolo Android TV Remote v2.
// Pareamento na porta 6467 (código de 6 caracteres mostrado na TV) e controle na porta 6466, ambos em TLS com o
// certificado do cliente. ADB (porta 5555) é opcional: quando conecta, libera captura de tela, apps e navegador.
using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using ConnectDesktop.Core.Cast;

namespace ConnectDesktop.Core.Tv.AndroidTv;

public sealed class AndroidTvClient : ITvClient
{
    private const int DefaultPairingPort = 6467;
    private const int DefaultRemotePort = 6466;
    private const int OutboundCapacity = 256;
    private const TvCapabilities BaseCapabilities = TvCapabilities.Remote | TvCapabilities.Text | TvCapabilities.OpenUrl | TvCapabilities.Power;
    private const TvCapabilities AdbCapabilities = TvCapabilities.ScreenCapture | TvCapabilities.Apps | TvCapabilities.OpenUrl | TvCapabilities.CastScreen;
    private static readonly TimeSpan TcpTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PairingTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ActiveTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AdbTimeout = TimeSpan.FromSeconds(35);

    private readonly object _gate = new();
    private readonly SemaphoreSlim _pairLock = new(1, 1);
    private readonly int _pairingPort;
    private readonly int _remotePort;

    private volatile TvConnectionState _state = TvConnectionState.Disconnected;
    private TvInfo? _tv;
    private TvCapabilities _capabilities = BaseCapabilities;

    // Estado da sessão atual; protegido por _gate.
    private int _gen;          // 0 = nenhuma sessão ativa
    private int _genCounter;
    private ControlSession? _control;
    private PairingSession? _pairing;
    private AdbClient? _adb;
    private AdbScreenCapture? _capture;
    private bool _disposed;

    public AndroidTvClient() : this(DefaultPairingPort, DefaultRemotePort)
    {
    }

    internal AndroidTvClient(int pairingPort, int remotePort)
    {
        _pairingPort = pairingPort;
        _remotePort = remotePort;
    }

    public TvBrand Brand => TvBrand.AndroidTv;

    public TvCapabilities Capabilities
    {
        get
        {
            lock (_gate)
            {
                return _capabilities;
            }
        }
    }

    public TvConnectionState State => _state;
    public TvInfo? Tv => _tv;
    public event Action<TvConnectionState>? StateChanged;

    /// <summary>
    /// Confere o código mostrado na TV. Retorna false se o código estiver errado (continua WaitingForCode).
    /// Com o código certo, envia o segredo, espera o secret_ack e fecha a porta 6467.
    /// </summary>
    public async Task<bool> SubmitPairingCodeAsync(string code)
    {
        PairingSession? pairing;
        lock (_gate)
            pairing = _pairing;
        if (pairing == null || State != TvConnectionState.WaitingForCode || !AndroidTvPairing.IsValidCode(code))
            return false;

        await _pairLock.WaitAsync();
        try
        {
            var secret = AndroidTvPairing.ComputeSecret(pairing.ClientCert, pairing.ServerCert, code);
            if (!AndroidTvPairing.CodeMatches(secret, code))
                return false;

            await SendFrameAsync(pairing.Ssl, AndroidTvPairing.BuildSecret(secret), CancellationToken.None);
            await ExpectAsync(pairing.Ssl, AndroidTvPairing.FieldSecretAck, CancellationToken.None);
            pairing.Done.TrySetResult(true);
            return true;
        }
        catch (Exception ex)
        {
            pairing.Done.TrySetException(ex);
            throw;
        }
        finally
        {
            _pairLock.Release();
        }
    }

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

        X509Certificate2? cert = null;
        try
        {
            bool pair = string.IsNullOrEmpty(clientKey);
            var key = pair ? AndroidTvPairing.CreateCredential() : clientKey!;
            cert = AndroidTvPairing.ImportCredential(key);

            if (pair)
            {
                await PairAsync(tv.Host, cert, gen, ct);
                SetState(TvConnectionState.Connecting);
            }

            await OpenControlAsync(tv.Host, cert, gen, ct);

            lock (_gate)
            {
                if (_gen != gen)
                    throw new IOException("Conexão com a TV perdida.");
            }
            SetState(TvConnectionState.Connected);
            _ = Task.Run(() => TryAdbAsync(gen));
            return key;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Android TV: falha ao conectar em {tv.Host}: {ex.Message}");
            // Só derruba se esta ainda for a sessão atual; sessão substituída já foi limpa por quem a trocou.
            bool mine;
            lock (_gate)
            {
                mine = _gen == gen;
                if (mine)
                    _gen = 0;
            }
            if (mine)
                await TeardownAsync();
            cert?.Dispose();
            throw;
        }
    }

    public async Task DisconnectAsync()
    {
        lock (_gate)
            _gen = 0;
        await TeardownAsync();
    }

    // ---- comandos ----

    public Task VolumeUpAsync() => PressAsync(24);

    public Task VolumeDownAsync() => PressAsync(25);

    /// <summary>Envia a tecla Mute (164). O protocolo não informa o estado atual; o valor de <paramref name="mute"/> não é enviado.</summary>
    public Task SetMuteAsync(bool mute) => PressAsync(164);

    public Task ChannelUpAsync() => PressAsync(166);

    public Task ChannelDownAsync() => PressAsync(167);

    /// <summary>Tecla POWER (26).</summary>
    public Task TurnOffAsync() => PressAsync(AndroidTvKeys.KeyPower);

    public async Task OpenUrlAsync(string url)
    {
        if (State != TvConnectionState.Connected)
            return;
        var adb = CurrentAdb();
        if (adb != null)
        {
            var command = "am start -a android.intent.action.VIEW -d " + QuoteForShell(url);
            await ShellSafeAsync(adb, command);
            return;
        }
        EnqueueControl(BuildAppLink(url));
    }

    public async Task LaunchAppAsync(string appId)
    {
        if (State != TvConnectionState.Connected)
            return;
        if (appId.Contains("://", StringComparison.Ordinal) || appId.StartsWith("intent:", StringComparison.OrdinalIgnoreCase))
        {
            EnqueueControl(BuildAppLink(appId));
            return;
        }
        var adb = CurrentAdb();
        if (adb == null || !IsPackageName(appId))
            return;
        await ShellSafeAsync(adb, $"monkey -p {appId} -c android.intent.category.LEANBACK_LAUNCHER 1");
    }

    public async Task<IReadOnlyList<TvApp>> ListAppsAsync()
    {
        var adb = CurrentAdb();
        if (State != TvConnectionState.Connected || adb == null)
            return Array.Empty<TvApp>();
        var output = await ShellSafeAsync(adb, "pm list packages -3");
        if (output == null)
            return Array.Empty<TvApp>();
        return output.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("package:", StringComparison.Ordinal))
            .Select(line => line["package:".Length..])
            .Where(IsPackageName)
            .Select(package => new TvApp(package, package))
            .ToList();
    }

    public async Task InsertTextAsync(string text)
    {
        if (State != TvConnectionState.Connected || string.IsNullOrEmpty(text))
            return;
        var adb = CurrentAdb();
        if (adb != null)
        {
            var escaped = text.Replace(" ", "%s");
            await ShellSafeAsync(adb, "input text " + QuoteForShell(escaped));
            return;
        }
        foreach (var c in text)
        {
            if (!AndroidTvKeys.TryKeyCodeForChar(c, out int code, out bool shift))
                continue;
            if (shift)
            {
                EnqueueKey(AndroidTvKeys.KeyShiftLeft, AndroidTvKeys.DirectionStartLong);
                EnqueueKey(code, AndroidTvKeys.DirectionShort);
                EnqueueKey(AndroidTvKeys.KeyShiftLeft, AndroidTvKeys.DirectionEndLong);
            }
            else
            {
                EnqueueKey(code, AndroidTvKeys.DirectionShort);
            }
        }
    }

    public Task SendEnterAsync() => PressAsync(AndroidTvKeys.KeyEnter);

    public Task DeleteCharactersAsync(int count)
    {
        for (int i = 0; i < count; i++)
            EnqueueKey(AndroidTvKeys.KeyDel, AndroidTvKeys.DirectionShort);
        return Task.CompletedTask;
    }

    /// <summary>O protocolo não tem aviso na TV: não faz nada.</summary>
    public Task ShowToastAsync(string message) => Task.CompletedTask;

    public async Task<byte[]?> CaptureScreenAsync(CancellationToken ct = default)
    {
        AdbScreenCapture? capture;
        lock (_gate)
            capture = _capture;
        if (State != TvConnectionState.Connected || capture == null)
            return null;
        try
        {
            return await capture.GetLatestJpegAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Android TV: falha ao capturar a tela: {ex.Message}");
            return null;
        }
    }

    // ---- ponteiro (sem mouse no protocolo: move é ignorado, clique e rolagem viram teclas) ----

    public void PointerMove(int dx, int dy)
    {
    }

    public void PointerClick() => EnqueueKey(AndroidTvKeys.KeyDpadCenter, AndroidTvKeys.DirectionShort);

    public void PointerScroll(int dx, int dy)
    {
        if (dy > 0)
            Button(TvButton.Up);
        else if (dy < 0)
            Button(TvButton.Down);
    }

    public void Button(TvButton button)
    {
        var code = AndroidTvKeys.KeyCodeOf(button);
        if (code is int keyCode)
            EnqueueKey(keyCode, AndroidTvKeys.DirectionShort);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        await DisconnectAsync();
    }

    // ---- pareamento (porta 6467) ----

    private async Task PairAsync(string host, X509Certificate2 cert, int gen, CancellationToken ct)
    {
        var (tcp, ssl) = await OpenTlsAsync(host, _pairingPort, cert, ct);
        var serverCert = new X509Certificate2(ssl.RemoteCertificate!);
        var pairing = new PairingSession(tcp, ssl, cert, serverCert);
        lock (_gate)
        {
            if (_gen != gen)
            {
                pairing.Dispose();
                throw new IOException("Conexão com a TV cancelada.");
            }
            _pairing = pairing;
        }

        try
        {
            await SendFrameAsync(ssl, AndroidTvPairing.BuildPairingRequest(), ct);
            await ExpectAsync(ssl, AndroidTvPairing.FieldPairingRequestAck, ct);
            await SendFrameAsync(ssl, AndroidTvPairing.BuildOptions(), ct);
            await ExpectAsync(ssl, AndroidTvPairing.FieldOptions, ct);
            await SendFrameAsync(ssl, AndroidTvPairing.BuildConfiguration(), ct);
            await ExpectAsync(ssl, AndroidTvPairing.FieldConfigurationAck, ct);

            SetState(TvConnectionState.WaitingForCode);
            await pairing.Done.Task.WaitAsync(PairingTimeout, ct);
        }
        finally
        {
            lock (_gate)
            {
                if (_pairing == pairing)
                    _pairing = null;
            }
            pairing.Dispose();
        }
    }

    // ---- controle (porta 6466) ----

    private async Task OpenControlAsync(string host, X509Certificate2 cert, int gen, CancellationToken ct)
    {
        var (tcp, ssl) = await OpenTlsAsync(host, _remotePort, cert, ct);
        var control = new ControlSession(host, tcp, ssl, cert, gen);
        lock (_gate)
        {
            if (_gen != gen)
            {
                control.Dispose();
                throw new IOException("Conexão com a TV cancelada.");
            }
            _control = control;
        }
        _ = Task.Run(() => ReadLoopAsync(control));
        _ = Task.Run(() => WriteLoopAsync(control));

        // Conectado quando a TV manda remote_set_active (ou remote_start).
        await control.ActiveTask.WaitAsync(ActiveTimeout, ct);
    }

    private async Task ReadLoopAsync(ControlSession control)
    {
        try
        {
            while (true)
            {
                var message = await ReadFrameAsync(control.Ssl, CancellationToken.None);
                HandleControlMessage(control, message);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Android TV: leitura do controle encerrada: {ex.Message}");
        }
        await OnControlLostAsync(control);
    }

    private async Task WriteLoopAsync(ControlSession control)
    {
        try
        {
            await foreach (var message in control.Outbound.Reader.ReadAllAsync())
                await SendFrameAsync(control.Ssl, message, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Android TV: falha ao enviar ao controle: {ex.Message}");
        }
        await OnControlLostAsync(control);
    }

    private static void HandleControlMessage(ControlSession control, ProtoMessage message)
    {
        if (message.Message(1) != null)
            EnqueueTo(control, AndroidTvRemoteMessages.BuildConfigure());
        if (message.Message(2) != null)
        {
            EnqueueTo(control, AndroidTvRemoteMessages.BuildSetActive());
            control.ActiveTcs.TrySetResult(true);
        }
        if (message.Message(8) is { } ping)
            EnqueueTo(control, AndroidTvRemoteMessages.BuildPingResponse(ping.Int32(1) ?? 0));
        if (message.Message(40) != null)
            control.ActiveTcs.TrySetResult(true);
        if (message.Message(3) != null)
            Debug.WriteLine("Android TV: remote_error recebido.");
    }

    private static void EnqueueTo(ControlSession control, byte[] message) =>
        control.Outbound.Writer.TryWrite(message);

    private void EnqueueControl(byte[] message)
    {
        ControlSession? control;
        lock (_gate)
            control = _control;
        if (control == null || State != TvConnectionState.Connected)
            return;
        EnqueueTo(control, message);
    }

    private void EnqueueKey(int keyCode, int direction) =>
        EnqueueControl(AndroidTvRemoteMessages.BuildKeyInject(keyCode, direction));

    private Task PressAsync(int keyCode)
    {
        EnqueueKey(keyCode, AndroidTvKeys.DirectionShort);
        return Task.CompletedTask;
    }

    private async Task OnControlLostAsync(ControlSession control)
    {
        lock (_gate)
        {
            if (_gen != control.Gen)
                return;
            _gen = 0;
        }
        Debug.WriteLine("Android TV: conexão perdida.");
        await TeardownAsync();
    }

    // ---- ADB opcional (em segundo plano, depois de conectar) ----

    private async Task TryAdbAsync(int gen)
    {
        ControlSession? control;
        lock (_gate)
            control = _gen == gen ? _control : null;
        if (control == null)
            return;

        try
        {
            using var timeout = new CancellationTokenSource(AdbTimeout);
            // A chave RSA é do próprio certificado do cliente: não é descartada aqui.
            var key = control.Cert.GetRSAPrivateKey();
            if (key == null)
                return;
            var adb = await AdbClient.TryConnectAsync(control.Host, key, timeout.Token);
            if (adb == null)
                return;

            var capture = new AdbScreenCapture(adb, FfmpegLocator.Find());
            bool attached;
            lock (_gate)
            {
                attached = _gen == gen && _control == control;
                if (attached)
                {
                    _adb = adb;
                    _capture = capture;
                    _capabilities = BaseCapabilities | AdbCapabilities;
                }
            }
            if (!attached)
            {
                await capture.DisposeAsync();
                await adb.DisposeAsync();
                return;
            }

            Debug.WriteLine("Android TV: ADB conectado.");
            // As capacidades cresceram: o controlador relê com um novo Connected.
            StateChanged?.Invoke(TvConnectionState.Connected);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Android TV: ADB indisponível: {ex.Message}");
        }
    }

    private AdbClient? CurrentAdb()
    {
        lock (_gate)
        {
            return _adb;
        }
    }

    private static async Task<string?> ShellSafeAsync(AdbClient adb, string command)
    {
        try
        {
            return await adb.ShellAsync(command, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Android TV: falha no comando ADB: {ex.Message}");
            return null;
        }
    }

    // ---- sessão e estado ----

    private async Task TeardownAsync()
    {
        ControlSession? control;
        PairingSession? pairing;
        AdbScreenCapture? capture;
        AdbClient? adb;
        lock (_gate)
        {
            control = _control;
            pairing = _pairing;
            capture = _capture;
            adb = _adb;
            _control = null;
            _pairing = null;
            _capture = null;
            _adb = null;
            _capabilities = BaseCapabilities;
        }

        pairing?.Done.TrySetException(new IOException("Pareamento encerrado."));
        pairing?.Dispose();
        control?.Dispose();
        if (capture != null)
            await capture.DisposeAsync();
        if (adb != null)
            await adb.DisposeAsync();
        SetState(TvConnectionState.Disconnected);
    }

    private void SetState(TvConnectionState state)
    {
        if (_state == state)
            return;
        _state = state;
        StateChanged?.Invoke(state);
    }

    // ---- utilitários ----

    private static async Task<(TcpClient Tcp, SslStream Ssl)> OpenTlsAsync(string host, int port, X509Certificate2 cert, CancellationToken ct)
    {
        var tcp = new TcpClient();
        try
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(TcpTimeout);
                await tcp.ConnectAsync(host, port, timeout.Token);
            }

            // Aceita o certificado da TV (ele é guardado pelo pareamento); a identidade vem do certificado do cliente.
            var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
            try
            {
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    ClientCertificates = new X509CertificateCollection { cert },
                }, ct);
            }
            catch
            {
                ssl.Dispose();
                throw;
            }
            return (tcp, ssl);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private static async Task SendFrameAsync(Stream stream, byte[] message, CancellationToken ct)
    {
        await stream.WriteAsync(AndroidTvProto.WithLengthPrefix(message), ct);
        await stream.FlushAsync(ct);
    }

    private static async Task<ProtoMessage> ReadFrameAsync(Stream stream, CancellationToken ct) =>
        ProtoMessage.Parse(await AndroidTvProto.ReadLengthPrefixedAsync(stream, ct));

    /// <summary>Lê a resposta do pareamento: status precisa ser 200 e o campo esperado precisa existir.</summary>
    private static async Task ExpectAsync(Stream stream, int field, CancellationToken ct)
    {
        var message = await ReadFrameAsync(stream, ct);
        if (!AndroidTvPairing.IsOk(message))
            throw new InvalidOperationException($"A TV respondeu com status {message.Int32(2)} no pareamento.");
        if (message.Message(field) == null)
            throw new InvalidOperationException($"Resposta inesperada no pareamento (campo {field} ausente).");
    }

    private static string QuoteForShell(string value) => "'" + value.Replace("'", "'\\''") + "'";

    private static bool IsPackageName(string id) =>
        id.Length > 0 && id.All(c => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '_');

    private static byte[] BuildAppLink(string url) => AndroidTvRemoteMessages.BuildAppLink(url);

    private sealed class PairingSession : IDisposable
    {
        public PairingSession(TcpClient tcp, SslStream ssl, X509Certificate2 clientCert, X509Certificate2 serverCert)
        {
            Tcp = tcp;
            Ssl = ssl;
            ClientCert = clientCert;
            ServerCert = serverCert;
        }

        public TcpClient Tcp { get; }
        public SslStream Ssl { get; }
        /// <summary>Certificado do cliente (pertence à sessão de controle; não é descartado aqui).</summary>
        public X509Certificate2 ClientCert { get; }
        public X509Certificate2 ServerCert { get; }
        public TaskCompletionSource<bool> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose()
        {
            Ssl.Dispose();
            Tcp.Dispose();
            ServerCert.Dispose();
        }
    }

    private sealed class ControlSession : IDisposable
    {
        public ControlSession(string host, TcpClient tcp, SslStream ssl, X509Certificate2 cert, int gen)
        {
            Host = host;
            Tcp = tcp;
            Ssl = ssl;
            Cert = cert;
            Gen = gen;
            Outbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(OutboundCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
            });
        }

        public string Host { get; }
        public TcpClient Tcp { get; }
        public SslStream Ssl { get; }
        public X509Certificate2 Cert { get; }
        public int Gen { get; }
        public Channel<byte[]> Outbound { get; }
        public TaskCompletionSource<bool> ActiveTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task ActiveTask => ActiveTcs.Task;

        public void Dispose()
        {
            Outbound.Writer.TryComplete();
            ActiveTcs.TrySetCanceled();
            Ssl.Dispose();
            Tcp.Dispose();
            Cert.Dispose();
        }
    }
}

/// <summary>Mensagens RemoteMessage do controle (protobuf). Sem prefixo de tamanho: o envio o acrescenta.</summary>
internal static class AndroidTvRemoteMessages
{
    /// <summary>Código usado em remote_configure e remote_set_active.</summary>
    private const int ActiveCode = 622;
    private const string DeviceModel = "Connect Desktop";
    private const string DeviceVendor = "Connect Desktop";
    private const string AppVersion = "1.0.7";
    private const string PackageName = "connect.desktop";

    public static byte[] BuildConfigure()
    {
        var deviceInfo = new ProtoWriter()
            .WriteString(1, DeviceModel)
            .WriteString(2, DeviceVendor)
            .WriteInt32(3, 1)
            .WriteString(4, "1")
            .WriteString(5, PackageName)
            .WriteString(6, AppVersion);
        var configure = new ProtoWriter()
            .WriteInt32(1, ActiveCode)
            .WriteMessage(2, deviceInfo);
        return new ProtoWriter().WriteMessage(1, configure).ToArray();
    }

    public static byte[] BuildSetActive() =>
        new ProtoWriter().WriteMessage(2, new ProtoWriter().WriteInt32(1, ActiveCode)).ToArray();

    public static byte[] BuildPingResponse(int value) =>
        new ProtoWriter().WriteMessage(9, new ProtoWriter().WriteInt32(1, value)).ToArray();

    public static byte[] BuildKeyInject(int keyCode, int direction) =>
        new ProtoWriter().WriteMessage(10, new ProtoWriter().WriteInt32(1, keyCode).WriteInt32(2, direction)).ToArray();

    public static byte[] BuildAppLink(string url) =>
        new ProtoWriter().WriteMessage(90, new ProtoWriter().WriteString(1, url)).ToArray();
}
