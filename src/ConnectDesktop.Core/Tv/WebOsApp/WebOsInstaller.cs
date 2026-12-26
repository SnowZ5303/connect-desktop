using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace ConnectDesktop.Core.Tv.WebOsApp;

/// <summary>
/// Instala o app na TV LG pelo Modo Desenvolvedor oficial: baixa a chave do Key Server (9991),
/// abre SSH como "prisoner" (9922), envia o .ipk por stdin e pede a instalação ao luna-send-pub.
/// Mesmo caminho que a ferramenta oficial ares-install usa.
/// </summary>
public sealed class WebOsInstaller : IWebOsInstaller
{
    private const int PadraoKeyPort = 9991;
    private const int PadraoSshPort = 9922;
    private const int LimiteChaveBytes = 64 * 1024;
    private const int TamanhoBloco = 16 * 1024;
    private const string UsuarioSsh = "prisoner";
    private const string PastaTemp = "/media/developer/temp";

    private static readonly Regex AppIdValido = new(@"^[a-z0-9.+-]+\z", RegexOptions.CultureInvariant);

    private readonly int _keyPort;
    private readonly int _sshPort;
    private readonly TimeSpan _tempoEtapa;
    private readonly TimeSpan _tempoInstalacao;

    /// <summary>Usa as portas padrão (9991 e 9922), 15 s por etapa e 90 s para a instalação.</summary>
    public WebOsInstaller()
        : this(PadraoKeyPort, PadraoSshPort, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(90))
    {
    }

    /// <summary>Construtor para testes: portas e tempo por etapa configuráveis (a instalação usa o mesmo tempo).</summary>
    internal WebOsInstaller(int keyPort, int sshPort, TimeSpan timeout)
        : this(keyPort, sshPort, timeout, timeout)
    {
    }

    private WebOsInstaller(int keyPort, int sshPort, TimeSpan tempoEtapa, TimeSpan tempoInstalacao)
    {
        _keyPort = keyPort;
        _sshPort = sshPort;
        _tempoEtapa = tempoEtapa;
        _tempoInstalacao = tempoInstalacao;
    }

    public async Task InstallAsync(string host, string passphrase, string appId, byte[] ipk,
        IProgress<WebOsInstallStep>? progress = null, CancellationToken ct = default)
    {
        // appId entra num comando de shell: só aceita caracteres seguros.
        if (appId is null || !AppIdValido.IsMatch(appId))
            throw new ArgumentException("appId inválido: use apenas a-z, 0-9, '.', '+' e '-'.", nameof(appId));
        ArgumentNullException.ThrowIfNull(ipk);
        ct.ThrowIfCancellationRequested();

        // O SSH.NET bloqueia ao abrir canal e executar comandos: todo o trabalho sai do thread de quem chama.
        await Task.Run(() => ExecutarAsync(host, passphrase, appId, ipk, progress, ct), ct);
    }

    private async Task ExecutarAsync(string host, string passphrase, string appId, byte[] ipk,
        IProgress<WebOsInstallStep>? progress, CancellationToken ct)
    {
        var caminhoIpk = $"{PastaTemp}/{appId}.ipk";
        SshClient? ssh = null;
        PrivateKeyFile? chave = null;
        try
        {
            progress?.Report(WebOsInstallStep.GettingKey);
            var bytesChave = await BaixarChaveAsync(host, ct);
            try
            {
                chave = await AbrirChaveAsync(bytesChave, passphrase.Trim());
            }
            finally
            {
                // a chave fica só em memória e é apagada mesmo quando não abre
                CryptographicOperations.ZeroMemory(bytesChave);
            }

            progress?.Report(WebOsInstallStep.Connecting);
            ssh = await ConectarAsync(host, chave, ct);

            progress?.Report(WebOsInstallStep.Uploading);
            await PrepararPastaAsync(ssh, ct);
            await EnviarIpkAsync(ssh, caminhoIpk, ipk, ct);

            progress?.Report(WebOsInstallStep.Installing);
            await InstalarAsync(ssh, appId, caminhoIpk, ct);

            progress?.Report(WebOsInstallStep.Done);
        }
        catch (Exception ex) when (ex is not WebOsInstallException and not OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw new WebOsInstallException(WebOsInstallError.Unreachable,
                "Falha inesperada ao falar com a TV.", ex);
        }
        finally
        {
            // Sempre, com ou sem erro: apaga o ipk (falha ignorada) e encerra o canal e o cliente,
            // para que qualquer comando ainda preso também termine.
            if (ssh is not null && ssh.IsConnected)
            {
                try
                {
                    using var limpezaCts = new CancellationTokenSource(_tempoEtapa);
                    using var rm = ssh.CreateCommand($"/bin/rm -f \"{caminhoIpk}\"");
                    await rm.ExecuteAsync(limpezaCts.Token).WaitAsync(limpezaCts.Token);
                }
                catch (Exception)
                {
                    // falha ao apagar o ipk é ignorada
                }

                try
                {
                    await Task.Run(() => ssh.Disconnect());
                }
                catch (Exception)
                {
                    // desconexão com falha não impede o resultado
                }
            }

            ssh?.Dispose();
            chave?.Dispose();
        }
    }

    private async Task<byte[]> BaixarChaveAsync(string host, CancellationToken ct)
    {
        using var etapaCts = CriarTokenEtapa(ct, _tempoEtapa);
        byte[] bytes;
        try
        {
            // MaxResponseDrainSize = 0: ao fechar o corpo cedo, a conexão é encerrada em vez de drenar o resto.
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, MaxResponseDrainSize = 0 });
            // Só os cabeçalhos antes; o corpo é lido em fluxo e para ao passar do limite.
            using var resposta = await http.GetAsync($"http://{host}:{_keyPort}/webos_rsa",
                HttpCompletionOption.ResponseHeadersRead, etapaCts.Token);
            if (resposta.StatusCode != HttpStatusCode.OK)
                throw new WebOsInstallException(WebOsInstallError.KeyServerOff,
                    "O Key Server da TV não respondeu com a chave. Ligue o Modo Desenvolvedor na TV.");

            await using var corpo = await resposta.Content.ReadAsStreamAsync(etapaCts.Token);
            try
            {
                bytes = await LerAteLimiteAsync(corpo, LimiteChaveBytes, etapaCts.Token);
            }
            catch (WebOsInstallException)
            {
                // passou do limite: cancela a requisição para fechar a conexão, sem baixar o resto
                etapaCts.Cancel();
                throw;
            }
        }
        catch (HttpRequestException ex) when (EhRecusada(ex))
        {
            throw new WebOsInstallException(WebOsInstallError.KeyServerOff,
                "Key Server da TV desligado (porta 9991 recusada). Ligue o Modo Desenvolvedor na TV.", ex);
        }
        catch (Exception ex) when (ex is not WebOsInstallException && !ct.IsCancellationRequested)
        {
            // tempo esgotado ou host inalcançável
            throw new WebOsInstallException(WebOsInstallError.Unreachable,
                "A TV não respondeu ao pedir a chave. Confira se ela está na mesma rede.", ex);
        }

        var texto = Encoding.UTF8.GetString(bytes);
        if (!texto.Contains("PRIVATE KEY", StringComparison.Ordinal))
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new WebOsInstallException(WebOsInstallError.KeyServerOff,
                "O Key Server da TV não devolveu uma chave válida.");
        }

        return bytes;
    }

    private static async Task<byte[]> LerAteLimiteAsync(Stream origem, int limite, CancellationToken ct)
    {
        using var memoria = new MemoryStream();
        var buffer = new byte[8192];
        int lidos;
        while ((lidos = await origem.ReadAsync(buffer, ct)) > 0)
        {
            if (memoria.Length + lidos > limite)
                throw new WebOsInstallException(WebOsInstallError.KeyServerOff,
                    "O Key Server da TV devolveu dados maiores que uma chave.");
            memoria.Write(buffer, 0, lidos);
        }
        return memoria.ToArray();
    }

    private static Task<PrivateKeyFile> AbrirChaveAsync(byte[] bytesChave, string passphrase)
    {
        // Sem token: o chamador apaga os bytes só depois que esta leitura termina.
        return Task.Run(() =>
        {
            try
            {
                using var fluxo = new MemoryStream(bytesChave, writable: false);
                return new PrivateKeyFile(fluxo, passphrase);
            }
            catch (Exception ex)
            {
                throw new WebOsInstallException(WebOsInstallError.WrongPassphrase,
                    "Não foi possível abrir a chave com essa senha. Confira a senha da chave.", ex);
            }
        });
    }

    private async Task<SshClient> ConectarAsync(string host, PrivateKeyFile chave, CancellationToken ct)
    {
        using var etapaCts = CriarTokenEtapa(ct, _tempoEtapa);
        var info = new ConnectionInfo(host, _sshPort, UsuarioSsh,
            new PrivateKeyAuthenticationMethod(UsuarioSsh, chave))
        {
            Timeout = _tempoEtapa
        };
        var ssh = new SshClient(info);
        // Não há chave de host conhecida: aceitamos, como a ferramenta oficial faz na rede local.
        ssh.HostKeyReceived += (_, e) => e.CanTrust = true;

        Task? conexao = null;
        try
        {
            conexao = ssh.ConnectAsync(etapaCts.Token);
            await conexao.WaitAsync(etapaCts.Token);
            return ssh;
        }
        catch (SshAuthenticationException ex)
        {
            ssh.Dispose();
            throw new WebOsInstallException(WebOsInstallError.WrongPassphrase,
                "A TV recusou a chave. Confira a senha da chave e se o Modo Desenvolvedor foi aceito na TV.", ex);
        }
        catch (Exception ex) when (ex is not WebOsInstallException && !ct.IsCancellationRequested)
        {
            ssh.Dispose();
            if (conexao is not null)
                ObservarSeFalhar(conexao);
            if (EhRecusada(ex))
                throw new WebOsInstallException(WebOsInstallError.DevModeOff,
                    "Modo Desenvolvedor desligado na TV (porta 9922 recusada).", ex);

            throw new WebOsInstallException(WebOsInstallError.Unreachable,
                "A TV não respondeu na conexão SSH. Confira se ela está na mesma rede.", ex);
        }
        catch
        {
            ssh.Dispose();
            if (conexao is not null)
                ObservarSeFalhar(conexao);
            throw;
        }
    }

    private async Task PrepararPastaAsync(SshClient ssh, CancellationToken ct)
    {
        const string comando = "/usr/bin/test -d /media/developer/temp || (/bin/mkdir -p /media/developer/temp && /bin/chmod 777 /media/developer/temp)";
        using var etapaCts = CriarTokenEtapa(ct, _tempoEtapa);
        int? codigo;
        try
        {
            using var cmd = ssh.CreateCommand(comando);
            await cmd.ExecuteAsync(etapaCts.Token).WaitAsync(etapaCts.Token);
            codigo = cmd.ExitStatus;
        }
        catch (Exception ex) when (ex is not WebOsInstallException && !ct.IsCancellationRequested)
        {
            throw new WebOsInstallException(WebOsInstallError.Unreachable,
                "A TV não respondeu ao preparar a pasta de envio.", ex);
        }

        if (codigo != 0)
            throw new WebOsInstallException(WebOsInstallError.InstallFailed,
                $"A TV não conseguiu preparar a pasta de envio (código {codigo}).");
    }

    private async Task EnviarIpkAsync(SshClient ssh, string caminhoIpk, byte[] ipk, CancellationToken ct)
    {
        // O SFTP não existe em muitas TVs: os bytes vão pelo stdin de um "cat".
        using var etapaCts = CriarTokenEtapa(ct, _tempoEtapa);
        var token = etapaCts.Token;
        int? codigo;
        try
        {
            using var cmd = ssh.CreateCommand($"/bin/cat > \"{caminhoIpk}\"");
            // Se o cat ficar preso, o WaitAsync libera a espera; o finally encerra o canal e a tarefa termina.
            var envio = Task.Run(() =>
            {
                var asyncResult = cmd.BeginExecute();
                using (var entrada = cmd.CreateInputStream())
                {
                    for (var deslocamento = 0; deslocamento < ipk.Length; deslocamento += TamanhoBloco)
                    {
                        token.ThrowIfCancellationRequested();
                        var tamanho = Math.Min(TamanhoBloco, ipk.Length - deslocamento);
                        entrada.Write(ipk, deslocamento, tamanho);
                    }
                }
                cmd.EndExecute(asyncResult);
            }, token);
            ObservarSeFalhar(envio);
            await envio.WaitAsync(token);
            codigo = cmd.ExitStatus;
        }
        catch (Exception ex) when (ex is not WebOsInstallException && !ct.IsCancellationRequested)
        {
            throw new WebOsInstallException(WebOsInstallError.Unreachable,
                "A TV não respondeu ao receber o pacote.", ex);
        }

        if (codigo != 0)
            throw new WebOsInstallException(WebOsInstallError.InstallFailed,
                $"A TV não aceitou o pacote no envio (código {codigo}).");
    }

    private async Task InstalarAsync(SshClient ssh, string appId, string caminhoIpk, CancellationToken ct)
    {
        var json = $"{{\"id\":\"{appId}\",\"ipkUrl\":\"{caminhoIpk}\",\"subscribe\":true}}";
        using var etapaCts = CriarTokenEtapa(ct, _tempoInstalacao);
        var resposta = new LunaInstallReply();
        LunaInstallResult? resultado;
        try
        {
            using var cmd = ssh.CreateCommand($"/usr/bin/luna-send-pub -i luna://com.webos.appInstallService/dev/install '{json}'");

            // O comando fica aberto até encerrarmos o canal: lemos a saída em fluxo e paramos no primeiro resultado.
            cmd.BeginExecute();
            var saida = cmd.OutputStream;
            var leitura = Task.Run(() => LerRespostaLuna(saida, resposta));
            ObservarSeFalhar(leitura);
            resultado = await leitura.WaitAsync(etapaCts.Token);
        }
        catch (Exception ex) when (ex is not WebOsInstallException && !ct.IsCancellationRequested)
        {
            throw new WebOsInstallException(WebOsInstallError.Unreachable,
                "A TV não respondeu a tempo ao pedido de instalação.", ex);
        }

        if (resultado is null)
            throw new WebOsInstallException(WebOsInstallError.InstallFailed,
                "A TV encerrou a instalação sem devolver um resultado.");

        if (!resultado.Success)
            throw new WebOsInstallException(WebOsInstallError.InstallFailed, resultado.Message);
    }

    private static LunaInstallResult? LerRespostaLuna(Stream saida, LunaInstallReply resposta)
    {
        var buffer = new byte[1024];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        var decodificador = Encoding.UTF8.GetDecoder();
        try
        {
            while (true)
            {
                var lidos = saida.Read(buffer, 0, buffer.Length);
                if (lidos <= 0)
                    return null;

                var n = decodificador.GetChars(buffer, 0, lidos, chars, 0);
                var decidido = resposta.Feed(new string(chars, 0, n));
                if (decidido is not null)
                    return decidido;
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return null; // canal fechado pelo lado de cá ou pela TV
        }
    }

    /// <summary>Marca a falha de uma tarefa abandonada como observada, para não virar exceção não observada.</summary>
    private static void ObservarSeFalhar(Task tarefa) =>
        tarefa.ContinueWith(t => _ = t.Exception,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);

    private static CancellationTokenSource CriarTokenEtapa(CancellationToken ct, TimeSpan tempo)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(tempo);
        return cts;
    }

    private static bool EhRecusada(Exception ex)
    {
        for (Exception? atual = ex; atual is not null; atual = atual.InnerException)
        {
            if (atual is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
                return true;
        }
        return false;
    }
}
