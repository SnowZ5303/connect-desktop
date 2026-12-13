// CONTRATO FIXO (escrito pelo main). Geradores: NÃO editar este arquivo.
// Se precisar mudar algo aqui, pergunte ao @main na sala.
using ConnectDesktop.Core.Layout;
using ConnectDesktop.Core.Platform;

namespace ConnectDesktop.Core.Tv;

/// <summary>Sistema da TV (v1.0.7: várias marcas). Projetores Android (Wanbo etc.) e Philco Android/Google TV = AndroidTv.</summary>
public enum TvBrand
{
    /// <summary>LG webOS (SSAP, portas 3001/3000).</summary>
    LgWebOs,
    /// <summary>Samsung Tizen 2016+ (WebSocket wss 8002 / ws 8001, REST 8001).</summary>
    SamsungTizen,
    /// <summary>Android TV / Google TV (protocolo Android TV Remote v2: pareamento 6467, controle 6466; ADB 5555 opcional).</summary>
    AndroidTv,
    /// <summary>Roku TV (ECP HTTP 8060).</summary>
    Roku
}

/// <summary>O que cada TV sabe fazer. A interface mostra só os botões suportados.</summary>
[Flags]
public enum TvCapabilities
{
    None = 0,
    /// <summary>Botões do controle remoto (<see cref="TvButton"/>).</summary>
    Remote = 1,
    /// <summary>Mouse/ponteiro (PointerMove/Click/Scroll) — habilita o mouse pela borda e o touchpad.</summary>
    Pointer = 2,
    /// <summary>InsertTextAsync/SendEnterAsync/DeleteCharactersAsync.</summary>
    Text = 4,
    /// <summary>ListAppsAsync/LaunchAppAsync.</summary>
    Apps = 8,
    /// <summary>OpenUrlAsync abre um link no navegador da TV.</summary>
    OpenUrl = 16,
    /// <summary>CaptureScreenAsync devolve imagens (ver a tela da TV no PC).</summary>
    ScreenCapture = 32,
    /// <summary>O navegador da TV toca H.264 por MediaSource: dá para mostrar a tela do PC na TV (precisa de OpenUrl).</summary>
    CastScreen = 64,
    /// <summary>ShowToastAsync mostra um aviso na TV.</summary>
    Toast = 128,
    /// <summary>TurnOffAsync.</summary>
    Power = 256,
}

/// <summary>TV encontrada na rede (ou digitada). Host = IP em texto ("192.168.0.114").</summary>
public sealed record TvInfo(string Host, string Name, TvBrand Brand = TvBrand.LgWebOs);

/// <summary>Estado da conexão com a TV.</summary>
public enum TvConnectionState
{
    Disconnected,
    Connecting,
    /// <summary>Esperando o usuário aceitar o aviso de pareamento na tela da TV (LG, Samsung).</summary>
    WaitingForPairing,
    Connected,
    /// <summary>A TV mostra um código e o app espera o usuário digitá-lo (Android TV): chame SubmitPairingCodeAsync.</summary>
    WaitingForCode,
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
/// Cliente da TV LG webOS (protocolo SSAP por WebSocket). Mesmo contrato de <see cref="ITvClient"/>.
/// Conexão: tenta wss://Host:3001 (aceitando o certificado autoassinado da TV) e, se falhar, ws://Host:3000.
/// </summary>
public interface ILgTvClient : ITvClient { }

/// <summary>
/// Cliente de TV de qualquer marca (v1.0.7). Implementações: LgTvClient, SamsungTvClient, AndroidTvClient, RokuTvClient.
/// Todos os métodos de comando são seguros de chamar de qualquer thread; se não estiver conectado ou a TV não tiver a
/// capacidade (<see cref="Capabilities"/>), não fazem nada (sem lançar). Listas vazias / null quando não suportado.
/// ConnectAsync: o parâmetro <c>clientKey</c> é a "credencial" salva da marca (LG: client-key; Samsung: token;
/// Android TV: certificado do cliente em base64 PKCS#12; Roku: ""), e o retorno é a credencial a salvar.
/// </summary>
public interface ITvClient : IAsyncDisposable
{
    TvBrand Brand { get; }
    /// <summary>Capacidades desta TV. Pode crescer depois de conectar (ex.: Android TV com ADB liga ScreenCapture).</summary>
    TvCapabilities Capabilities { get; }
    /// <summary>
    /// Android TV: com o estado em WaitingForCode, envia o código mostrado na TV (6 caracteres hexadecimais).
    /// Retorna false se o código estiver errado (o estado continua WaitingForCode). Outras marcas: retorna false.
    /// </summary>
    Task<bool> SubmitPairingCodeAsync(string code);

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

/// <summary>Procura TVs na rede local (todas as marcas de <see cref="TvBrand"/>).</summary>
public interface ITvDiscovery
{
    /// <summary>
    /// Varre as sub-redes locais (IPv4, /22 a /30) testando TCP 3001/3000 (LG), 8002/8001 (Samsung), 6466/6467 (Android TV) e 8060 (Roku),
    /// em paralelo e com tempo curto por host. A marca vem das portas; o nome vem da própria TV quando possível
    /// (Samsung: GET http://IP:8001/api/v2/ → device.name; Roku: GET http://IP:8060/query/device-info → user-device-name/friendly-device-name),
    /// senão da resolução reversa, senão "TV &lt;Marca&gt; (IP)". Nunca lança; respeita <paramref name="ct"/>. Dura no máximo ~6 s.
    /// </summary>
    Task<IReadOnlyList<TvInfo>> ScanAsync(CancellationToken ct = default);
    /// <summary>Testa um IP digitado (todas as marcas). Null se nenhuma porta conhecida responder.</summary>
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
