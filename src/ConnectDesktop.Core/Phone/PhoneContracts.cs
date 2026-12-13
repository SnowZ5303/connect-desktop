// CONTRATO FIXO (escrito pelo main). Geradores: NÃO editar este arquivo.
// Se precisar mudar algo aqui, pergunte ao @main na sala.
//
// Visualizador web no celular: o Connect Desktop serve uma página (HTTP, porta 8766 por padrão)
// que o celular abre no navegador, na mesma rede. Abas "PC" (ver e controlar o PC) e "TV"
// (controle remoto, touchpad e tela da TV LG).
//
// ROTAS HTTP (servidor = PhoneServer):
//   GET  /                     → página (PhonePage.Html()). Sempre servida; a página pede o código se não tiver token.
//   GET  /manifest.json        → manifesto PWA simples (nome "Connect Desktop", display "fullscreen").
//   POST /api/pair             → corpo JSON {"code":"123456","name":"Galaxy S23"}
//                                 200 {"token":"...","id":"..."} | 401 {"error":"code"} | 429 {"error":"locked","retryAfter":60}
//   GET  /api/me?token=...     → 200 {"id","name","tv":true|false,"tvName":"..."} | 401
//   WS   /ws/ctl?token=...     → comandos de controle (texto JSON, um por frame; ver abaixo). Servidor envia
//                                 {"t":"hello","w":1920,"h":1080,"tv":true} ao abrir e {"t":"tv","on":bool} quando a TV muda.
//   WS   /ws/pc?token=...&q=1080p60 → vídeo do PC: frames binários fMP4 (H.264, mesmo formato do PC → TV,
//                                 codec 'video/mp4; codecs="avc1.64002A"'); cliente manda stats JSON como na TV (opcional).
//   WS   /ws/tv?token=...      → tela da TV: um frame binário = um JPEG (960x540). O servidor manda o próximo
//                                 quando o cliente responder com o texto "next" (controle de fluxo, ~2-3 qps).
//   Token inválido/ausente em /ws/* → 401 sem upgrade.
//
// COMANDOS em /ws/ctl (campo "t"):
//   PC:  {"t":"move","dx":-3,"dy":5}            mover relativo (modo touchpad), pixels do PC
//        {"t":"abs","x":0.52,"y":0.31}          mover absoluto (modo toque direto), 0..1 da área de trabalho
//        {"t":"btn","b":"left|right|middle","down":true}
//        {"t":"click","b":"left|right|middle","n":1|2}   clique simples ou duplo
//        {"t":"wheel","dx":0,"dy":120}         120 = um clique de roda, dy>0 = para cima
//        {"t":"key","hid":41,"down":true}      tecla HID (ver HidKeys / Contracts.cs)
//        {"t":"combo","hids":[227,43]}          aperta em ordem e solta ao contrário (ex.: Win+Tab)
//        {"t":"text","s":"olá"}                 digitar texto (Unicode)
//   TV:  {"t":"tvbtn","name":"Home"}             nome de TvButton (Up, Down, Left, Right, Enter, Back, Home, ...)
//        {"t":"tvmove","dx":4,"dy":-2} {"t":"tvclick"} {"t":"tvscroll","dx":0,"dy":1}
//        {"t":"tvtext","s":"abc"} {"t":"tventer"} {"t":"tvdel","n":1}
//        {"t":"tvpower"}                        desligar a TV
//   Comando desconhecido ou inválido → ignorado (sem derrubar a conexão).
using System.Net;
using ConnectDesktop.Core.Cast;
using ConnectDesktop.Core.Platform;
using ConnectDesktop.Core.Tv;

namespace ConnectDesktop.Core.Phone;

/// <summary>Celular autorizado (o token em si nunca é guardado, só o hash).</summary>
public sealed record PhoneDeviceInfo(string Id, string Name, DateTime AuthorizedAtUtc, DateTime? LastSeenUtc);

/// <summary>
/// Autorização por código de 6 dígitos. O código aparece no app; o celular digita uma vez e recebe um token
/// (32 bytes aleatórios, base64url) que fica salvo no navegador. Persistência em AppSettings.PhoneDevices.
/// Thread-safe. Nunca lança (exceto argumentos nulos).
/// </summary>
public interface IPhoneAuth
{
    /// <summary>Código atual (6 dígitos, gerado com RandomNumberGenerator). Muda após cada pareamento bem-sucedido.</summary>
    string CurrentCode { get; }
    void RegenerateCode();

    /// <summary>
    /// Confere o código (comparação em tempo constante). Certo → cria o celular, salva e devolve (token, id).
    /// Errado → null. Depois de 5 erros seguidos (de qualquer IP) bloqueia por 60 s: <paramref name="lockedSeconds"/> &gt; 0 e null.
    /// </summary>
    (string Token, string Id)? TryPair(string code, string deviceName, IPAddress remote, out int lockedSeconds);

    /// <summary>Token válido → celular (e atualiza LastSeenUtc, sem salvar a cada chamada). Inválido → null.</summary>
    PhoneDeviceInfo? Validate(string? token);

    IReadOnlyList<PhoneDeviceInfo> Devices { get; }
    /// <summary>Remove o celular; conexões abertas dele devem cair (o servidor escuta Changed e revalida).</summary>
    void Revoke(string id);
    event Action? Changed;
}

/// <summary>Ações que o servidor executa no PC e na TV. Implementado no App (PhoneController). Nunca lança.</summary>
public interface IPhoneActions
{
    ScreenBounds DesktopBounds { get; }
    void MouseMoveRelative(int dx, int dy);
    /// <summary>x, y de 0 a 1 sobre DesktopBounds.</summary>
    void MouseMoveNormalized(double x, double y);
    void MouseButton(MouseButton button, bool down);
    void MouseWheel(int dx, int dy);
    void Key(ushort hid, bool down);
    /// <summary>Digita texto Unicode (no Windows: SendInput com KEYEVENTF_UNICODE).</summary>
    void TypeText(string text);
    /// <summary>Cliente da TV se estiver conectada; senão null.</summary>
    ILgTvClient? Tv { get; }
    string? TvName { get; }
    /// <summary>Dispara quando a TV conecta/desconecta.</summary>
    event Action? TvChanged;
}

/// <summary>Servidor web do celular. Implementação: PhoneServer(IPhoneAuth, IPhoneActions, Func&lt;CastPreset, IVideoSource&gt;).</summary>
public interface IPhoneServer : IAsyncDisposable
{
    /// <summary>Escuta em IPAddress.Any:port (0 = porta livre). Lança se não conseguir abrir a porta.</summary>
    Task StartAsync(int port, CancellationToken ct = default);
    /// <summary>Fecha tudo. Idempotente.</summary>
    Task StopAsync();
    bool IsRunning { get; }
    int Port { get; }
    /// <summary>Celulares com /ws/ctl aberto agora.</summary>
    int ConnectedCount { get; }
    /// <summary>Conexões/estado mudaram (pode vir de qualquer thread).</summary>
    event Action? Changed;
    event Action<string>? Error;
}
