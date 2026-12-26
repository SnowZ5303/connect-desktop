using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ConnectDesktop.Core.Cast;

/// <summary>
/// Servidor HTTP mínimo da função "Aquecer a TV": entrega uma página clara em tela cheia e o tempo restante.
/// Rotas: "/" (página) e "/status" (JSON {"running":bool,"remaining":segundos}). Para sozinho no fim do tempo.
/// </summary>
public sealed class TvWarmupServer : IAsyncDisposable
{
    /// <summary>Duração máxima aceita (valores maiores são limitados a ela).</summary>
    public static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(30);

    /// <summary>Tempo extra em que o servidor ainda responde "/status" com running=false depois do fim.</summary>
    private static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(5);

    /// <summary>Tempo máximo para ler a requisição inteira.</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    private const int MaxRequestBytes = 8192;

    private readonly object _gate = new();
    private Session? _session;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                Session? s = _session;
                return s != null && !s.Ended && s.RemainingNow() > TimeSpan.Zero;
            }
        }
    }

    public int Port
    {
        get
        {
            lock (_gate) return _session?.Port ?? 0;
        }
    }

    /// <summary>Tempo que falta (zero se parado).</summary>
    public TimeSpan Remaining
    {
        get
        {
            lock (_gate)
            {
                Session? s = _session;
                return s == null || s.Ended ? TimeSpan.Zero : s.RemainingNow();
            }
        }
    }

    /// <summary>Disparado uma vez quando o tempo acaba sozinho (não dispara em StopAsync). Vem de outra thread.</summary>
    public event Action? Finished;

    /// <summary>Começa a contar e a atender. port 0 = porta livre. Lança se a porta estiver ocupada.</summary>
    public Task StartAsync(int port, TimeSpan duration, IPAddress? allowedClient, CancellationToken ct = default)
    {
        if (duration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(duration), "A duração precisa ser maior que zero.");
        if (duration > MaxDuration) duration = MaxDuration;

        Session session;
        lock (_gate)
        {
            if (_session is { Ended: false }) return Task.CompletedTask;

            // Se sobrou um servidor na folga de 5 s, ele é fechado antes de abrir a porta de novo.
            Session? leftover = _session;
            _session = null;
            leftover?.Close();

            var listener = new TcpListener(IPAddress.Any, port);
            int boundPort;
            try
            {
                listener.Start();
                boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            catch
            {
                listener.Stop();
                throw;
            }

            session = new Session(listener, duration, allowedClient, boundPort);
            _session = session;
            // Com o _gate preso, o registro é guardado antes de qualquer Detach de outra thread. Se o ct já
            // estiver cancelado, o Detach roda aqui dentro e o registro é liberado pelo Unregister abaixo.
            session.Registration = ct.Register(() => Detach(session));
            if (session.IsClosed) session.Registration.Unregister();
        }

        _ = AcceptLoopAsync(session);
        _ = WatchAsync(session);
        return Task.CompletedTask;
    }

    /// <summary>Para na hora. A página da TV percebe em poucos segundos e fica preta. Idempotente.</summary>
    public Task StopAsync()
    {
        Session? session;
        lock (_gate)
        {
            session = _session;
        }
        if (session != null) Detach(session);
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    /// <summary>Tira a sessão do campo atual (se ainda for ela) e fecha o listener.</summary>
    private void Detach(Session session)
    {
        lock (_gate)
        {
            if (_session == session) _session = null;
            session.Close();
        }
    }

    /// <summary>Espera o tempo da sessão; no fim marca como encerrada, avisa uma vez e fica na folga de 5 s.</summary>
    private async Task WatchAsync(Session session)
    {
        try
        {
            await Task.Delay(session.Duration, session.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        lock (_gate)
        {
            if (_session != session || session.Ended) return;
            session.Ended = true;
        }

        RaiseFinished();

        try
        {
            await Task.Delay(CloseGrace, session.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        Detach(session);
    }

    /// <summary>Avisa cada assinante; uma exceção em um deles não impede os outros.</summary>
    private void RaiseFinished()
    {
        Action? handler = Finished;
        if (handler == null) return;
        foreach (Delegate d in handler.GetInvocationList())
        {
            try
            {
                ((Action)d).Invoke();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("TvWarmupServer finished: " + ex.Message);
            }
        }
    }

    private async Task AcceptLoopAsync(Session session)
    {
        try
        {
            while (!session.Token.IsCancellationRequested)
            {
                TcpClient client = await session.Listener.AcceptTcpClientAsync(session.Token);
                _ = Task.Run(() => HandleClientAsync(client, session));
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("TvWarmupServer accept: " + ex.Message);
        }
    }

    private async Task HandleClientAsync(TcpClient client, Session session)
    {
        using (client)
        {
            try
            {
                if (!IsAllowed(client, session.Allowed))
                {
                    Debug.WriteLine("TvWarmupServer: conexão recusada de " + client.Client.RemoteEndPoint);
                    return;
                }

                NetworkStream stream = client.GetStream();
                using var timeout = new CancellationTokenSource(RequestTimeout);
                string? request = await ReadRequestAsync(stream, timeout.Token);
                if (request == null) return;

                string target = RequestTarget(request);
                if (target == "/")
                {
                    int total = (int)Math.Ceiling(session.Duration.TotalSeconds);
                    byte[] html = Encoding.UTF8.GetBytes(TvWarmupPage.Html(total));
                    await WriteResponseAsync(stream, "200 OK", "text/html; charset=utf-8", html);
                }
                else if (target == "/status")
                {
                    (bool running, TimeSpan remaining) = Snapshot(session);
                    long seconds = running ? (long)Math.Ceiling(remaining.TotalSeconds) : 0;
                    string json = "{\"running\":" + (running ? "true" : "false") +
                                  ",\"remaining\":" + seconds.ToString(CultureInfo.InvariantCulture) + "}";
                    await WriteResponseAsync(stream, "200 OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json));
                }
                else
                {
                    await WriteResponseAsync(stream, "404 Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Não encontrado"));
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("TvWarmupServer conexão: " + ex.GetType().Name + " " + ex.Message);
            }
        }
    }

    /// <summary>Estado de uma sessão: parada, encerrada ou rodando com o tempo que falta.</summary>
    private (bool running, TimeSpan remaining) Snapshot(Session session)
    {
        lock (_gate)
        {
            if (_session != session || session.Ended) return (false, TimeSpan.Zero);
            TimeSpan left = session.RemainingNow();
            return (left > TimeSpan.Zero, left);
        }
    }

    private static bool IsAllowed(TcpClient client, IPAddress? allowed)
    {
        if (allowed == null) return true;
        if (client.Client.RemoteEndPoint is not IPEndPoint remote) return false;
        return remote.Address.MapToIPv4().Equals(allowed.MapToIPv4());
    }

    private static async Task<string?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var builder = new StringBuilder();
        byte[] chunk = new byte[1024];
        while (builder.Length < MaxRequestBytes)
        {
            int room = Math.Min(chunk.Length, MaxRequestBytes - builder.Length);
            int n = await stream.ReadAsync(chunk.AsMemory(0, room), ct);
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

    private static async Task WriteResponseAsync(NetworkStream stream, string status, string contentType, byte[] body)
    {
        byte[] head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head);
        if (body.Length > 0) await stream.WriteAsync(body);
    }

    /// <summary>Uma sessão do servidor: listener, relógio monotônico e o estado de encerramento (protegido pelo _gate).</summary>
    private sealed class Session
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        public Session(TcpListener listener, TimeSpan duration, IPAddress? allowed, int port)
        {
            Listener = listener;
            Duration = duration;
            Allowed = allowed;
            Port = port;
            Token = Cts.Token;
        }

        public TcpListener Listener { get; }
        public TimeSpan Duration { get; }
        public IPAddress? Allowed { get; }
        public int Port { get; }
        private int _closed;

        public CancellationTokenSource Cts { get; } = new();

        /// <summary>Token do Cts, guardado aqui para não tocar no Cts depois que ele for descartado.</summary>
        public CancellationToken Token { get; }

        /// <summary>Registro no token de cancelamento do StartAsync (liberado no Close).</summary>
        public CancellationTokenRegistration Registration { get; set; }

        /// <summary>Verdadeiro quando o tempo acabou (lido e escrito sob o _gate).</summary>
        public bool Ended { get; set; }

        public bool IsClosed => Volatile.Read(ref _closed) != 0;

        public TimeSpan RemainingNow()
        {
            TimeSpan left = Duration - _clock.Elapsed;
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }

        /// <summary>Fecha uma vez só: cancela, para o listener, libera o registro e descarta o Cts.</summary>
        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            try
            {
                Cts.Cancel();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("TvWarmupServer cancel: " + ex.Message);
            }

            try
            {
                Listener.Stop();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("TvWarmupServer stop: " + ex.Message);
            }

            try
            {
                Registration.Unregister();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("TvWarmupServer registro: " + ex.Message);
            }

            try
            {
                Cts.Dispose();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("TvWarmupServer dispose: " + ex.Message);
            }
        }
    }
}
