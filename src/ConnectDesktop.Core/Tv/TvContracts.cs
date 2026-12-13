// CONTRATO FIXO (escrito pelo main). Geradores: NÃO editar este arquivo.
// Se precisar mudar algo aqui, pergunte ao @main na sala.
using ConnectDesktop.Core.Layout;
using ConnectDesktop.Core.Platform;

namespace ConnectDesktop.Core.Tv;

/// <summary>TV encontrada na rede (ou digitada). Host = IP em texto ("192.168.0.114").</summary>
public sealed record TvInfo(string Host, string Name);

/// <summary>Estado da conexão com a TV.</summary>
public enum TvConnectionState
{
    Disconnected,
    Connecting,
    /// <summary>Esperando o usuário aceitar o aviso de pareamento na tela da TV.</summary>
    WaitingForPairing,
    Connected
}

/// <summary>
/// Botões do controle remoto, enviados pelo soquete de ponteiro ("type:button\nname:&lt;NOME&gt;\n\n").
/// O nome enviado é <c>ToString().ToUpperInvariant()</c>, exceto os dígitos (D0..D9 viram "0".."9").
/// </summary>
public enum TvButton
{
    Up, Down, Left, Right, Enter, Back, Home, Exit, Menu, Info,
    VolumeUp, VolumeDown, Mute, ChannelUp, ChannelDown,
    Play, Pause, Stop, Rewind, FastForward,
    Red, Green, Yellow, Blue,
    D0, D1, D2, D3, D4, D5, D6, D7, D8, D9
}

/// <summary>App instalado na TV (de ssap://com.webos.applicationManager/listLaunchPoints).</summary>
public sealed record TvApp(string Id, string Title);

/// <summary>
/// Cliente da TV LG webOS (protocolo SSAP por WebSocket).
/// Conexão: tenta wss://Host:3001 (aceitando o certificado autoassinado da TV) e, se falhar, ws://Host:3000.
/// Todos os métodos de comando são seguros de chamar de qualquer thread; se não estiver conectado, não fazem nada (sem lançar).
/// </summary>
public interface ILgTvClient : IAsyncDisposable
{
    TvConnectionState State { get; }
    /// <summary>TV atual (null antes de ConnectAsync).</summary>
    TvInfo? Tv { get; }
    /// <summary>Dispara em qualquer thread.</summary>
    event Action<TvConnectionState>? StateChanged;

    /// <summary>
    /// Conecta e registra. <paramref name="clientKey"/> = chave salva de um pareamento anterior (null/"" = parear de novo,
    /// a TV mostra o aviso e o estado passa por WaitingForPairing). Retorna a client-key (nova ou a mesma) quando registrar.
    /// Também abre o soquete de ponteiro (ssap://com.webos.service.networkinput/getPointerInputSocket).
    /// Lança em falha de conexão, recusa do usuário ou tempo esgotado (60 s esperando o aceite).
    /// </summary>
    Task<string> ConnectAsync(TvInfo tv, string? clientKey, CancellationToken ct = default);
    Task DisconnectAsync();

    // ---- comandos SSAP ----
    Task VolumeUpAsync();
    Task VolumeDownAsync();
    Task SetMuteAsync(bool mute);
    Task ChannelUpAsync();
    Task ChannelDownAsync();
    /// <summary>ssap://system/turnOff</summary>
    Task TurnOffAsync();
    /// <summary>ssap://system.launcher/open { target: url } (abre no navegador da TV).</summary>
    Task OpenUrlAsync(string url);
    /// <summary>ssap://system.launcher/launch { id }</summary>
    Task LaunchAppAsync(string appId);
    /// <summary>Lista de apps; vazia em erro.</summary>
    Task<IReadOnlyList<TvApp>> ListAppsAsync();
    /// <summary>ssap://com.webos.service.ime/insertText { text, replace: false } (só funciona com um campo de texto aberto na TV).</summary>
    Task InsertTextAsync(string text);
    /// <summary>ssap://com.webos.service.ime/sendEnterKey</summary>
    Task SendEnterAsync();
    /// <summary>ssap://com.webos.service.ime/deleteCharacters { count }</summary>
    Task DeleteCharactersAsync(int count);
    /// <summary>ssap://system.notifications/createToast { message }</summary>
    Task ShowToastAsync(string message);

    /// <summary>
    /// Foto da tela: ssap://tv/executeOneShot → payload.imageUri (https://Host:3001/...capture.jpg), baixada por HTTPS
    /// aceitando o certificado da TV. Retorna os bytes do JPEG (960x540) ou null em erro/sem conexão. Nunca lança (exceto cancelamento).
    /// </summary>
    Task<byte[]?> CaptureScreenAsync(CancellationToken ct = default);

    // ---- soquete de ponteiro (síncronos: só põem numa fila, não bloqueiam; usados da thread do hook) ----
    void PointerMove(int dx, int dy);
    void PointerClick();
    /// <summary>dy positivo = rolar para cima (mesma convenção de MouseWheelEvent, já dividido em "cliques").</summary>
    void PointerScroll(int dx, int dy);
    void Button(TvButton button);
}

/// <summary>Procura TVs LG webOS na rede local.</summary>
public interface ITvDiscovery
{
    /// <summary>
    /// Varre as sub-redes locais (IPv4, /22 a /30) testando TCP 3001 e 3000 (tempo curto por host, muitos em paralelo).
    /// Host com 3001 ou 3000 aberto vira candidato; o nome vem da resolução reversa (Dns.GetHostEntryAsync) ou "TV LG (IP)".
    /// Nunca lança; respeita <paramref name="ct"/>. Dura no máximo ~5 s.
    /// </summary>
    Task<IReadOnlyList<TvInfo>> ScanAsync(CancellationToken ct = default);
    /// <summary>Testa um IP digitado. Null se as portas 3001/3000 não responderem.</summary>
    Task<TvInfo?> ProbeAsync(string host, CancellationToken ct = default);
}

/// <summary>
/// Mouse e teclado do PC na TV pela borda da tela (usada no PC principal ou sozinho, sem PC secundário).
/// - Assina os eventos de <see cref="IInputCapture"/> (já criado; Start chama capture.Start, Dispose chama Stop).
/// - Fora da TV: quando o mouse encosta na borda <see cref="Side"/> movendo-se para ela, e <see cref="CanEnter"/> retorna true,
///   entra na TV: liga SuppressLocalInput e passa a mandar o movimento ao ponteiro da TV.
/// - Na TV: guarda um cursor virtual (1920x1080) que começa colado na borda de entrada; se ele voltar a passar dessa borda,
///   sai da TV e põe o cursor do PC na borda <see cref="Side"/> (inset 2), na posição correspondente.
/// - Ctrl+Alt+Esc na TV: sai na hora (cursor no centro da tela).
/// - Teclas e botões: <see cref="TvKeyMap"/>.
/// </summary>
public interface ITvEdgeSession : IDisposable
{
    ScreenSide Side { get; set; }
    /// <summary>Consultada antes de entrar (ex.: false se o mouse estiver no PC secundário). Padrão: sempre true.</summary>
    Func<bool>? CanEnter { get; set; }
    bool IsOnTv { get; }
    /// <summary>true ao entrar, false ao sair. Dispara na thread do hook.</summary>
    event Action<bool>? OnTvChanged;
    void Start();
}
