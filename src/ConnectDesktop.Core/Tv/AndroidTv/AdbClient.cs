// Dono: g16. Cliente ADB por TCP (porta 5555): handshake com chave RSA, shell e streams multiplexados por localId.
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace ConnectDesktop.Core.Tv.AndroidTv;

/// <summary>Cliente ADB mínimo: shell e streams (exec:/shell:) sem o programa adb.</summary>
public sealed class AdbClient : IAsyncDisposable
{
    private const int DefaultPort = 5555;
    private const int MaxShellOutput = 1024 * 1024;
    private const int StreamQueueCapacity = 256;
    private static readonly TimeSpan PushTimeout = TimeSpan.FromSeconds(2);
    private const string KeyName = " ConnectDesktop";
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AuthTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(10);

    private readonly RSA _key;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    // Estado protegido por _gate.
    private readonly Dictionary<uint, AdbStream> _streams = new();
    private readonly Dictionary<uint, TaskCompletionSource<uint>> _opening = new();
    private uint _nextLocalId;

    private TcpClient? _tcp;
    private NetworkStream? _netStream;
    private CancellationTokenSource? _loopCts;
    private Task? _readLoop;
    private volatile bool _connected;
    private volatile bool _disposed;

    private AdbClient(RSA key)
    {
        _key = key;
    }

    public bool IsConnected => _connected && !_disposed;

    /// <summary>
    /// Conecta na TV (porta 5555). Devolve null se a porta estiver fechada, recusada ou sem resposta em 5 s.
    /// Na primeira vez a TV pode pedir "Permitir depuração?": espera até 30 s pelo AUTH aceito.
    /// Nunca lança: qualquer falha (inclusive chave RSA inválida) devolve null.
    /// </summary>
    public static Task<AdbClient?> TryConnectAsync(string host, RSA key, CancellationToken ct = default)
        => TryConnectAsync(host, DefaultPort, key, ct);

    /// <summary>Mesmo que <see cref="TryConnectAsync(string, RSA, CancellationToken)"/>, com porta informada (testes).</summary>
    internal static async Task<AdbClient?> TryConnectAsync(string host, int port, RSA key, CancellationToken ct = default)
    {
        AdbClient? client = null;
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(host);
            ArgumentNullException.ThrowIfNull(key);

            client = new AdbClient(key);
            await client.ConnectSocketAsync(host, port, ct);
            await client.HandshakeAsync(ct);
            client.StartReadLoop();
            var connected = client;
            client = null;
            return connected;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (client is not null)
            {
                try
                {
                    await client.DisposeAsync();
                }
                catch (Exception)
                {
                    // Descarte de uma conexão que já falhou: nada a fazer.
                }
            }
        }
    }

    /// <summary>Executa um comando de shell e junta a saída (no máximo 1 MB).</summary>
    public async Task<string> ShellAsync(string command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        await using Stream stream = await OpenStreamAsync("shell:" + command, ct);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (output.Length < MaxShellOutput)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(), ct);
            if (read == 0)
                break;
            int take = (int)Math.Min(read, MaxShellOutput - output.Length);
            output.Write(buffer, 0, take);
        }
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
    }

    /// <summary>Abre um serviço ADB (ex.: "exec:screenrecord ...") e devolve o stream de leitura dos dados.</summary>
    public async Task<Stream> OpenStreamAsync(string service, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(service);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsConnected)
            throw new IOException("Sem conexão ADB.");

        uint localId;
        lock (_gate)
        {
            localId = ++_nextLocalId;
        }

        var stream = new AdbStream(this, localId);
        var opened = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _streams[localId] = stream;
            _opening[localId] = opened;
        }

        try
        {
            await SendAsync(new AdbMessage(AdbProtocol.Open, localId, 0, Encoding.UTF8.GetBytes(service + "\0")), ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(OpenTimeout);
            await opened.Task.WaitAsync(timeout.Token);
            return stream;
        }
        catch (Exception)
        {
            lock (_gate)
            {
                _streams.Remove(localId);
                _opening.Remove(localId);
            }
            stream.Complete();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        _connected = false;

        _loopCts?.Cancel();
        _tcp?.Dispose();
        if (_readLoop is not null)
            await _readLoop;
        _loopCts?.Dispose();
    }

    private static bool IsConnectFailure(Exception ex) =>
        ex is IOException or SocketException or AdbProtocolException or OperationCanceledException
            or System.Security.Cryptography.CryptographicException or ObjectDisposedException;

    private Stream NetStream => _netStream ?? throw new IOException("Sem conexão ADB.");

    private async Task ConnectSocketAsync(string host, int port, CancellationToken ct)
    {
        _tcp = new TcpClient { NoDelay = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeout);
        await _tcp.ConnectAsync(host, port, timeout.Token);
        _netStream = _tcp.GetStream();
    }

    /// <summary>Handshake: CNXN, depois AUTH TOKEN (assinatura e, se recusada, chave pública).</summary>
    private async Task HandshakeAsync(CancellationToken ct)
    {
        await SendAsync(new AdbMessage(AdbProtocol.Cnxn, AdbProtocol.Version, AdbProtocol.MaxData,
            Encoding.UTF8.GetBytes("host::\0")), ct);

        var message = await ReceiveAsync(ConnectTimeout, ct);
        bool tokenSent = false;
        bool keySent = false;
        while (true)
        {
            if (message.Command == AdbProtocol.Cnxn)
                return;

            if (message.Command != AdbProtocol.Auth || message.Arg0 != AdbProtocol.AuthToken)
                throw new AdbProtocolException("Resposta inesperada no handshake ADB.");

            if (!tokenSent)
            {
                // Assina o token já hasheado (SHA-1 em PKCS#1), como o adb faz.
                var signature = _key.SignHash(message.Data, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1);
                await SendAsync(new AdbMessage(AdbProtocol.Auth, AdbProtocol.AuthSignature, 0, signature), ct);
                tokenSent = true;
            }
            else if (!keySent)
            {
                // Chave desconhecida pela TV: envia a chave pública e espera o usuário aceitar na TV.
                var publicKey = AdbProtocol.EncodePublicKey(_key) + KeyName + "\0";
                await SendAsync(new AdbMessage(AdbProtocol.Auth, AdbProtocol.AuthRsaPublicKey, 0,
                    Encoding.UTF8.GetBytes(publicKey)), ct);
                keySent = true;
            }
            else
            {
                throw new AdbProtocolException("Depuração recusada pela TV.");
            }

            message = await ReceiveAsync(AuthTimeout, ct);
        }
    }

    private async Task<AdbMessage> ReceiveAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        return await AdbProtocol.ReadMessageAsync(NetStream, linked.Token);
    }

    private void StartReadLoop()
    {
        _loopCts = new CancellationTokenSource();
        _connected = true;
        _readLoop = ReadLoopAsync(_loopCts.Token);
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        Exception? error = null;
        try
        {
            while (true)
            {
                var message = await AdbProtocol.ReadMessageAsync(NetStream, ct);
                await HandleAsync(message, ct);
            }
        }
        catch (Exception ex)
        {
            // Conexão caiu, foi fechada ou veio cabeçalho inválido: encerra todos os streams.
            error = ex;
        }
        finally
        {
            _connected = false;
            FailAll(new IOException("Conexão ADB encerrada.", error));
        }
    }

    private async Task HandleAsync(AdbMessage message, CancellationToken ct)
    {
        switch (message.Command)
        {
            case AdbProtocol.Okay:
                // OKAY(remoteId, localId): confirma a abertura do serviço.
                lock (_gate)
                {
                    if (_streams.TryGetValue(message.Arg1, out var opened))
                        opened.RemoteId = message.Arg0;
                    if (_opening.Remove(message.Arg1, out var pending))
                        pending.TrySetResult(message.Arg0);
                }
                break;

            case AdbProtocol.Wrte:
            {
                // WRTE(remoteId, localId, dados): entrega ao stream e responde OKAY.
                AdbStream? stream = null;
                lock (_gate)
                {
                    _streams.TryGetValue(message.Arg1, out stream);
                }
                // Backpressure: se a fila do stream estiver cheia, espera o consumidor (sem descartar dados).
                // Se ninguém ler por PushTimeout, fecha esse stream para não travar os outros.
                if (stream is not null)
                {
                    using var pushTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    pushTimeout.CancelAfter(PushTimeout);
                    try
                    {
                        await stream.PushAsync(message.Data, pushTimeout.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        Debug.WriteLine($"ADB: stream {message.Arg1} fechado: fila cheia por {PushTimeout.TotalSeconds} s sem leitura.");
                        await CloseStalledStreamAsync(stream, message.Arg0);
                        break;
                    }
                }
                await SendAsync(new AdbMessage(AdbProtocol.Okay, message.Arg1, message.Arg0, Array.Empty<byte>()), ct);
                break;
            }

            case AdbProtocol.Clse:
            {
                // CLSE(remoteId, localId): a TV fechou o serviço (ou recusou a abertura).
                bool wasOpening = false;
                AdbStream? closed = null;
                lock (_gate)
                {
                    if (_opening.Remove(message.Arg1, out var pending))
                    {
                        pending.TrySetException(new IOException("Serviço ADB recusado pela TV."));
                        wasOpening = true;
                    }
                    _streams.Remove(message.Arg1, out closed);
                }
                closed?.Complete();
                if (closed is not null && !wasOpening)
                    await SendAsync(new AdbMessage(AdbProtocol.Clse, message.Arg1, message.Arg0, Array.Empty<byte>()), ct);
                break;
            }

            default:
                // CNXN/AUTH fora do handshake não são esperados: ignorados.
                break;
        }
    }

    private async Task SendAsync(AdbMessage message, CancellationToken ct)
    {
        var bytes = AdbProtocol.Encode(message);
        await _sendLock.WaitAsync(ct);
        try
        {
            await NetStream.WriteAsync(bytes, ct);
            await NetStream.FlushAsync(ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Encerra um stream pelo lado local: remove do mapa e avisa a TV com CLSE.</summary>
    private void ReleaseStream(AdbStream stream)
    {
        uint? remoteId;
        bool removed;
        lock (_gate)
        {
            removed = _streams.Remove(stream.LocalId);
            remoteId = stream.RemoteId;
        }
        stream.Complete();
        if (removed && remoteId is uint remote && IsConnected)
            _ = SendCloseQuietlyAsync(stream.LocalId, remote);
    }

    /// <summary>Marca o stream travado como encerrado (o consumidor ainda lê o que já está na fila) e avisa a TV com CLSE.</summary>
    private async Task CloseStalledStreamAsync(AdbStream stream, uint remoteId)
    {
        bool removed;
        lock (_gate)
        {
            removed = _streams.Remove(stream.LocalId);
        }
        stream.Complete();
        if (removed)
            await SendCloseQuietlyAsync(stream.LocalId, remoteId);
    }

    private async Task SendCloseQuietlyAsync(uint localId, uint remoteId)
    {
        try
        {
            await SendAsync(new AdbMessage(AdbProtocol.Clse, localId, remoteId, Array.Empty<byte>()), CancellationToken.None);
        }
        catch (Exception)
        {
            // Conexão já caiu: não há o que avisar.
        }
    }

    private void FailAll(Exception error)
    {
        List<AdbStream> streams;
        List<TaskCompletionSource<uint>> opening;
        lock (_gate)
        {
            streams = new List<AdbStream>(_streams.Values);
            opening = new List<TaskCompletionSource<uint>>(_opening.Values);
            _streams.Clear();
            _opening.Clear();
        }
        foreach (var pending in opening)
            pending.TrySetException(error);
        foreach (var stream in streams)
            stream.Complete(error);
    }

    /// <summary>Stream de leitura de um serviço ADB: os blocos WRTE recebidos entram num canal sem limite.</summary>
    private sealed class AdbStream : Stream
    {
        private readonly AdbClient _owner;
        private readonly Channel<byte[]> _chunks = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(StreamQueueCapacity) { FullMode = BoundedChannelFullMode.Wait });
        private byte[]? _current;
        private int _position;
        private bool _released;

        public AdbStream(AdbClient owner, uint localId)
        {
            _owner = owner;
            LocalId = localId;
        }

        public uint LocalId { get; }

        /// <summary>Id remoto (da TV), definido quando o OKAY de abertura chega; protegido pelo gate do cliente.</summary>
        public uint? RemoteId { get; set; }

        /// <summary>Enfileira um bloco; espera se a fila estiver cheia. Ignora se o stream já foi fechado.</summary>
        public async ValueTask PushAsync(byte[] data, CancellationToken ct)
        {
            if (data.Length == 0)
                return;
            try
            {
                await _chunks.Writer.WriteAsync(data, ct);
            }
            catch (ChannelClosedException)
            {
                // Stream fechado pelo consumidor ou pela conexão: os dados não têm para onde ir.
            }
        }

        public void Complete(Exception? error = null) => _chunks.Writer.TryComplete(error);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_current is null || _position >= _current.Length)
            {
                // Lança a exceção do canal se o serviço falhou; devolve 0 no fim normal.
                if (!await _chunks.Reader.WaitToReadAsync(cancellationToken))
                    return 0;
                if (_chunks.Reader.TryRead(out var next))
                {
                    _current = next;
                    _position = 0;
                }
            }

            int count = Math.Min(buffer.Length, _current.Length - _position);
            _current.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_released)
            {
                _released = true;
                _owner.ReleaseStream(this);
            }
            base.Dispose(disposing);
        }
    }
}
