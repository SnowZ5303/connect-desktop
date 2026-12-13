using System.ComponentModel;
using System.Diagnostics;

namespace ConnectDesktop.Core.Cast;

/// <summary>
/// Gera o fMP4 da tela com o FFmpeg (ddagrab + codificador). Tenta h264_nvenc e, se não sair vídeo,
/// cai para h264_mf (Media Foundation). Um processo por instância; descartar para parar.
/// </summary>
public sealed class FfmpegVideoSource : IVideoSource
{
    private const string NvencEncoder = "h264_nvenc";
    private const string MediaFoundationEncoder = "h264_mf";
    private static readonly TimeSpan FirstBytesTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StderrDrainTimeout = TimeSpan.FromSeconds(1);
    private const int StderrKeepLines = 20;
    private const int ReadBufferSize = 64 * 1024;

    private readonly string? _ffmpegPath;
    private readonly object _lock = new();
    private Process? _process;
    private Stream? _output;
    private string _encoderName = string.Empty;
    private string _lastError = string.Empty;
    private bool _disposed;

    /// <param name="ffmpegPath">Caminho do executável; null = <see cref="FfmpegLocator.Find"/>.</param>
    public FfmpegVideoSource(string? ffmpegPath = null)
    {
        _ffmpegPath = ffmpegPath ?? FfmpegLocator.Find();
    }

    public Stream Output => _output ?? throw new InvalidOperationException("Chame StartAsync antes de ler Output.");

    public string EncoderName => _encoderName;

    public async Task StartAsync(CastPreset preset, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_process != null) throw new InvalidOperationException("A fonte de vídeo já foi iniciada.");

        if (string.IsNullOrEmpty(_ffmpegPath) || !File.Exists(_ffmpegPath))
            throw new CastUnavailableException("FFmpeg não encontrado. Reinstale o Connect Desktop ou instale o FFmpeg.");
        if (!OperatingSystem.IsWindows())
            throw new CastUnavailableException("Transmitir a tela só funciona no Windows por enquanto.");

        if (await TryStartAsync(preset, NvencEncoder, ct)) return;
        if (await TryStartAsync(preset, MediaFoundationEncoder, ct)) return;

        throw new CastUnavailableException($"Não foi possível iniciar a captura de tela: {_lastError}");
    }

    /// <summary>Monta os argumentos do FFmpeg para o preset e o codificador (testável).</summary>
    internal static string BuildArgs(CastPreset p, string encoder)
    {
        int kbps = p.BitrateKbps;
        int gop = p.Fps * 2;

        string filter = $"ddagrab=output_idx=0:framerate={p.Fps}:draw_mouse=1";
        if (p.Width != 1920 || p.Height != 1080)
            filter += $",scale_d3d11=width={p.Width}:height={p.Height}";

        string encArgs;
        switch (encoder)
        {
            case NvencEncoder:
                encArgs = $"-c:v h264_nvenc -preset p1 -tune ull -rc cbr -b:v {kbps}k -maxrate {kbps}k -bufsize {kbps}k -g {gop} -bf 0 -profile:v high -level 4.2 -flags +low_delay -delay 0 -rc-lookahead 0 -no-scenecut 1 -zerolatency 1";
                break;
            case MediaFoundationEncoder:
                filter += ",hwdownload,format=bgra";
                encArgs = $"-c:v h264_mf -hw_encoding 1 -rate_control cbr -b:v {kbps}k -g {gop} -bf 0 -scenario display_remoting -pix_fmt nv12 -delay 0";
                break;
            default:
                throw new ArgumentException($"Codificador desconhecido: {encoder}", nameof(encoder));
        }

        // Entrada e saída com o mínimo de buffer: o fMP4 sai quadro a quadro, sem esperar fragmento acumulado.
        return "-hide_banner -loglevel error -fflags nobuffer -flags low_delay -probesize 32 -analyzeduration 0 " +
               $"-f lavfi -i {filter} {encArgs} " +
               "-f mp4 -flush_packets 1 -muxdelay 0 -muxpreload 0 -movflags empty_moov+default_base_moof+frag_every_frame -frag_duration 1 pipe:1";
    }

    /// <summary>
    /// Inicia o FFmpeg com o codificador dado e espera os primeiros bytes do stdout (até 3 s).
    /// Retorna false (processo já encerrado) se o processo sair ou não entregar nada no prazo.
    /// </summary>
    private async Task<bool> TryStartAsync(CastPreset preset, string encoder, CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _ffmpegPath!,
            Arguments = BuildArgs(preset, encoder),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            process.Dispose();
            _lastError = ex.Message;
            return false;
        }

        var stderrLines = new Queue<string>();
        Task stderrTask = CollectStderrAsync(process.StandardError, stderrLines);
        Stream stdout = process.StandardOutput.BaseStream;
        var buffer = new byte[ReadBufferSize];

        Task<int> firstRead = stdout.ReadAsync(buffer, 0, buffer.Length);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task timeout = Task.Delay(FirstBytesTimeout, timeoutCts.Token);
        await Task.WhenAny(firstRead, timeout);
        timeoutCts.Cancel();

        if (firstRead.IsCompletedSuccessfully && firstRead.Result > 0)
        {
            int n = firstRead.Result;
            byte[] prefix = buffer.AsSpan(0, n).ToArray();
            bool disposed;
            lock (_lock)
            {
                disposed = _disposed;
                if (!disposed)
                {
                    _process = process;
                    _output = new PrefixedStream(prefix, stdout);
                    _encoderName = encoder;
                }
            }
            if (!disposed) return true;

            await KillAndWaitAsync(process);
            process.Dispose();
            throw new ObjectDisposedException(nameof(FfmpegVideoSource));
        }

        string lastLine = await StopAndCollectErrorAsync(process, stderrTask, stderrLines);
        _lastError = lastLine.Length > 0 ? lastLine : "o FFmpeg não entregou vídeo";
        ct.ThrowIfCancellationRequested();
        return false;
    }

    /// <summary>Lê o stderr em segundo plano e guarda só as últimas linhas não vazias.</summary>
    private static async Task CollectStderrAsync(StreamReader reader, Queue<string> lines)
    {
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                if (line.Trim().Length == 0) continue;
                lock (lines)
                {
                    lines.Enqueue(line);
                    if (lines.Count > StderrKeepLines) lines.Dequeue();
                }
            }
        }
        catch (IOException)
        {
            // Processo morreu ou pipe fechado: fim da leitura.
        }
        catch (InvalidOperationException)
        {
            // Processo descartado enquanto lia: fim da leitura.
        }
    }

    /// <summary>Mata o processo, espera o stderr terminar e devolve a última linha de erro.</summary>
    private static async Task<string> StopAndCollectErrorAsync(Process process, Task stderrTask, Queue<string> stderrLines)
    {
        await KillAndWaitAsync(process);
        await Task.WhenAny(stderrTask, Task.Delay(StderrDrainTimeout));

        string last;
        lock (stderrLines)
        {
            last = stderrLines.Count > 0 ? stderrLines.Last() : string.Empty;
        }
        process.Dispose();
        return last;
    }

    /// <summary>Mata a árvore do processo e espera até 2 s pela saída.</summary>
    private static async Task KillAndWaitAsync(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Já saiu.
        }
        catch (Win32Exception)
        {
            // Não foi possível matar (já encerrado por outro motivo).
        }

        try
        {
            using var exitCts = new CancellationTokenSource(ExitTimeout);
            await process.WaitForExitAsync(exitCts.Token);
        }
        catch (OperationCanceledException)
        {
            // Tempo esgotado: segue mesmo assim.
        }
    }

    public async ValueTask DisposeAsync()
    {
        Process? process;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            process = _process;
        }

        if (process != null)
        {
            await KillAndWaitAsync(process);
            process.Dispose();
        }

        _output?.Dispose();
    }

    /// <summary>Entrega primeiro os bytes já lidos (para não perder o início do fMP4) e depois o stdout.</summary>
    private sealed class PrefixedStream : Stream
    {
        private readonly byte[] _prefix;
        private readonly Stream _inner;
        private int _prefixPos;

        public PrefixedStream(byte[] prefix, Stream inner)
        {
            _prefix = prefix;
            _inner = inner;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_prefixPos < _prefix.Length)
            {
                int n = Math.Min(count, _prefix.Length - _prefixPos);
                Buffer.BlockCopy(_prefix, _prefixPos, buffer, offset, n);
                _prefixPos += n;
                return n;
            }
            return _inner.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_prefixPos < _prefix.Length)
            {
                int n = Math.Min(buffer.Length, _prefix.Length - _prefixPos);
                _prefix.AsMemory(_prefixPos, n).CopyTo(buffer);
                _prefixPos += n;
                return ValueTask.FromResult(n);
            }
            return _inner.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
