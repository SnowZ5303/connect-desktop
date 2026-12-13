// CONTRATO FIXO (escrito pelo main). Geradores: NÃO editar este arquivo.
// Se precisar mudar algo aqui, pergunte ao @main na sala.
using System.Net;

namespace ConnectDesktop.Core.Cast;

/// <summary>Qualidade da transmissão PC → TV. BitrateKbps em kbit/s (CBR).</summary>
public sealed record CastPreset(string Id, int Width, int Height, int Fps, int BitrateKbps)
{
    public static CastPreset P1080p60 { get; } = new("1080p60", 1920, 1080, 60, 12000);
    public static CastPreset P720p60 { get; } = new("720p60", 1280, 720, 60, 6000);
    public static CastPreset P1080p30 { get; } = new("1080p30", 1920, 1080, 30, 8000);
    public static IReadOnlyList<CastPreset> All { get; } = new[] { P1080p60, P720p60, P1080p30 };
    public static CastPreset ById(string? id) => All.FirstOrDefault(p => p.Id == id) ?? P1080p60;
}

/// <summary>
/// Fonte de vídeo: produz um fluxo MP4 fragmentado (H.264, init "ftyp+moov" seguido de "moof+mdat" por quadro)
/// pronto para MediaSource com codec avc1.64002A. Cada instância serve UM espectador; descartar para parar.
/// </summary>
public interface IVideoSource : IAsyncDisposable
{
    /// <summary>Inicia a captura e a compressão. Lança <see cref="CastUnavailableException"/> se não houver como gerar vídeo.</summary>
    Task StartAsync(CastPreset preset, CancellationToken ct = default);
    /// <summary>Bytes do fMP4 em ordem. Termina (Read = 0) quando a fonte para.</summary>
    Stream Output { get; }
    /// <summary>Codificador em uso, para exibir/log (ex.: "h264_nvenc", "h264_mf").</summary>
    string EncoderName { get; }
}

/// <summary>Sem FFmpeg, sem placa compatível etc. Message já em português legível.</summary>
public sealed class CastUnavailableException : Exception
{
    public CastUnavailableException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>Estatística enviada pela página da TV a cada ~1 s (texto JSON no WebSocket).</summary>
public sealed record CastStats(double Fps, int BufferMs, int Dropped, int Stalls, int Width, int Height);

/// <summary>
/// Servidor HTTP + WebSocket mínimo (TcpListener, sem HttpListener/admin) que entrega a página do player e o vídeo.
/// Rotas: "/" (página HTML do player), "/ws" (WebSocket: servidor manda binário fMP4; cliente manda texto JSON de CastStats).
/// Só aceita conexões de <c>allowedClient</c> (null = qualquer um da rede). Um espectador por vez: um novo "/ws" derruba o anterior.
/// Para cada "/ws" chama a fábrica para criar um <see cref="IVideoSource"/> novo e o descarta quando o cliente sai.
/// </summary>
public interface IScreenCastServer : IAsyncDisposable
{
    /// <summary>Escuta em IPAddress.Any:<paramref name="port"/> (0 = porta livre automática).</summary>
    Task StartAsync(int port, CastPreset preset, Func<IVideoSource> sourceFactory, IPAddress? allowedClient, CancellationToken ct = default);
    Task StopAsync();
    bool IsRunning { get; }
    /// <summary>Porta efetiva depois de StartAsync.</summary>
    int Port { get; }
    /// <summary>true enquanto há um espectador com vídeo saindo.</summary>
    bool HasViewer { get; }
    /// <summary>Disparam em qualquer thread.</summary>
    event Action<CastStats>? StatsReceived;
    event Action<bool>? ViewerChanged;
    /// <summary>Erro da fonte de vídeo (ex.: FFmpeg saiu). Mensagem legível.</summary>
    event Action<string>? Error;
}
