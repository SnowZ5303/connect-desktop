// Dono: g16. Captura da tela da TV por ADB: screenrecord + ffmpeg (último JPEG), com reserva em screencap -p (PNG).
using System.ComponentModel;
using System.Diagnostics;

namespace ConnectDesktop.Core.Tv.AndroidTv;

/// <summary>
/// Fornece o quadro mais recente da TV. Com ffmpeg, o screenrecord (H.264) é convertido em JPEG em segundo plano.
/// Sem ffmpeg, ou se o screenrecord falhar, cada chamada usa screencap -p (devolve PNG).
/// </summary>
public sealed class AdbScreenCapture : IAsyncDisposable
{
    private const string RecordService = "exec:screenrecord --output-format=h264 --size 1280x720 --bit-rate 4000000 --time-limit 180 -";
    private const string FfmpegArguments = "-f h264 -fflags nobuffer -flags low_delay -i pipe:0 -vf fps=30 -f image2pipe -c:v mjpeg -q:v 5 pipe:1";
    private const string ScreencapService = "exec:screencap -p";
    private static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan NoFrameLimit = TimeSpan.FromSeconds(10);

    private readonly AdbClient _adb;
    private readonly string? _ffmpegPath;
    private readonly object _gate = new();
    private readonly TaskCompletionSource _firstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Estado protegido por _gate.
    private byte[]? _latest;
    private CancellationTokenSource? _cts;
    private Task? _pump;
    private Process? _ffmpeg;
    private DateTime _pumpStartedUtc;

    private volatile bool _recordingBroken;
    private volatile bool _disposed;

    public AdbScreenCapture(AdbClient adb, string? ffmpegPath)
    {
        ArgumentNullException.ThrowIfNull(adb);
        _adb = adb;
        _ffmpegPath = string.IsNullOrWhiteSpace(ffmpegPath) ? null : ffmpegPath;
    }

    /// <summary>
    /// Último quadro disponível (JPEG pelo ffmpeg, ou PNG pelo screencap de reserva).
    /// Na primeira chamada espera até 3 s pelo primeiro quadro. Devolve null se indisponível.
    /// </summary>
    public async Task<byte[]?> GetLatestJpegAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_adb.IsConnected)
            return null;

        if (_ffmpegPath is { } ffmpegPath && !_recordingBroken)
        {
            StartRecordingOnce(ffmpegPath);
            if (GetLatest() is null)
                await WaitFirstFrameAsync(ct);
            if (GetLatest() is null && DateTime.UtcNow - PumpStartedUtc() > NoFrameLimit)
                _recordingBroken = true;
            if (!_recordingBroken)
                return GetLatest();
        }

        return await CaptureScreencapAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;

        CancellationTokenSource? cts;
        Task? pump;
        Process? ffmpeg;
        lock (_gate)
        {
            cts = _cts;
            pump = _pump;
            ffmpeg = _ffmpeg;
        }

        cts?.Cancel();
        KillFfmpeg(ffmpeg);
        if (pump is not null)
        {
            try
            {
                await pump.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception)
            {
                // O bombeamento já foi cancelado; erros dele não importam aqui.
            }
        }
        ffmpeg?.Dispose();
        cts?.Dispose();
    }

    private void StartRecordingOnce(string ffmpegPath)
    {
        lock (_gate)
        {
            if (_pump is not null)
                return;
            _cts = new CancellationTokenSource();
            _pumpStartedUtc = DateTime.UtcNow;
            var token = _cts.Token;
            _pump = Task.Run(() => RecordLoopAsync(ffmpegPath, token));
        }
    }

    private async Task RecordLoopAsync(string ffmpegPath, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(ffmpegPath, FfmpegArguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            var ffmpeg = Process.Start(psi) ?? throw new IOException("Não foi possível iniciar o ffmpeg.");

            bool stopped;
            lock (_gate)
            {
                _ffmpeg = ffmpeg;
                stopped = ct.IsCancellationRequested;
            }
            if (stopped)
            {
                KillFfmpeg(ffmpeg);
                return;
            }

            ffmpeg.BeginErrorReadLine(); // drena o stderr do ffmpeg
            Task frames = ReadFramesAsync(ffmpeg.StandardOutput.BaseStream, ct);
            var input = ffmpeg.StandardInput.BaseStream;
            try
            {
                // Cada screenrecord dura até 180 s; ao acabar, abre outro e continua alimentando o mesmo ffmpeg.
                while (!ct.IsCancellationRequested)
                {
                    await using Stream recording = await _adb.OpenStreamAsync(RecordService, ct);
                    long copied = await CopyAsync(recording, input, ct);
                    if (copied == 0)
                        throw new IOException("O screenrecord não enviou dados.");
                }
            }
            finally
            {
                try
                {
                    ffmpeg.StandardInput.Close();
                }
                catch (IOException)
                {
                    // ffmpeg já encerrou.
                }
            }
            await frames;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // screenrecord ou ffmpeg falhou: as próximas chamadas usam screencap -p.
            _recordingBroken = true;
        }
    }

    private static async Task<long> CopyAsync(Stream source, Stream destination, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            int read = await source.ReadAsync(buffer.AsMemory(), ct);
            if (read == 0)
                return total;
            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            total += read;
        }
    }

    /// <summary>Lê o MJPEG do ffmpeg e guarda só o último quadro completo (FFD8 … FFD9).</summary>
    private async Task ReadFramesAsync(Stream stdout, CancellationToken ct)
    {
        var chunk = new byte[64 * 1024];
        using var accumulated = new MemoryStream();
        while (true)
        {
            int read = await stdout.ReadAsync(chunk.AsMemory(), ct);
            if (read == 0)
                return;
            accumulated.Write(chunk, 0, read);
            ExtractFrames(accumulated);
        }
    }

    private void ExtractFrames(MemoryStream accumulated)
    {
        byte[] data = accumulated.GetBuffer();
        int length = (int)accumulated.Length;
        int pos = 0;
        int keep;
        byte[]? last = null;
        while (true)
        {
            int start = FindMarker(data, length, pos, 0xD8);
            if (start < 0)
            {
                // Sem início de quadro: guarda só um FF solto no fim (pode ser o começo do próximo marcador).
                keep = length > pos && data[length - 1] == 0xFF ? length - 1 : length;
                break;
            }
            int end = FindMarker(data, length, start + 2, 0xD9);
            if (end < 0)
            {
                keep = start;
                break;
            }
            last = data.AsSpan(start, end + 2 - start).ToArray();
            pos = end + 2;
        }

        if (last is not null)
        {
            lock (_gate)
            {
                _latest = last;
            }
            _firstFrame.TrySetResult();
        }

        byte[] rest = data.AsSpan(keep, length - keep).ToArray();
        accumulated.SetLength(0);
        accumulated.Position = 0;
        accumulated.Write(rest, 0, rest.Length);
    }

    private static int FindMarker(byte[] data, int length, int from, byte second)
    {
        for (int i = from; i < length - 1; i++)
        {
            if (data[i] == 0xFF && data[i + 1] == second)
                return i;
        }
        return -1;
    }

    private async Task<byte[]?> CaptureScreencapAsync(CancellationToken ct)
    {
        try
        {
            await using Stream stream = await _adb.OpenStreamAsync(ScreencapService, ct);
            using var png = new MemoryStream();
            await stream.CopyToAsync(png, ct);
            return png.Length > 0 ? png.ToArray() : null;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return null;
        }
    }

    private async Task WaitFirstFrameAsync(CancellationToken ct)
    {
        try
        {
            await _firstFrame.Task.WaitAsync(FirstFrameTimeout, ct);
        }
        catch (TimeoutException)
        {
            // Sem quadro ainda: devolve null nesta chamada.
        }
    }

    private byte[]? GetLatest()
    {
        lock (_gate)
        {
            return _latest;
        }
    }

    private DateTime PumpStartedUtc()
    {
        lock (_gate)
        {
            return _pump is null ? DateTime.UtcNow : _pumpStartedUtc;
        }
    }

    private static void KillFfmpeg(Process? ffmpeg)
    {
        if (ffmpeg is null)
            return;
        try
        {
            if (!ffmpeg.HasExited)
                ffmpeg.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Já encerrou.
        }
        catch (Win32Exception)
        {
            // Sem permissão ou já encerrado.
        }
    }
}
