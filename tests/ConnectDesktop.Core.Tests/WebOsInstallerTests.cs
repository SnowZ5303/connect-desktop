using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ConnectDesktop.Core.Tv.WebOsApp;
using Renci.SshNet;
using Xunit;

namespace ConnectDesktop.Core.Tests;

public sealed class LunaInstallReplyTests
{
    [Fact]
    public void Sucesso_com_state_installed()
    {
        var reply = new LunaInstallReply();

        var resultado = reply.Feed("{\"returnValue\":true,\"details\":{\"state\":\"installed\"}}");

        Assert.NotNull(resultado);
        Assert.True(resultado!.Success);
    }

    [Fact]
    public void Falha_com_state_FAILED_usa_reason()
    {
        var reply = new LunaInstallReply();

        var resultado = reply.Feed("{\"returnValue\":true,\"details\":{\"state\":\"failed\",\"reason\":\"INSTALL_ERROR\"}}");

        Assert.NotNull(resultado);
        Assert.False(resultado!.Success);
        Assert.Contains("INSTALL_ERROR", resultado.Message);
    }

    [Fact]
    public void Estado_install_failed_com_espaco_falha()
    {
        var reply = new LunaInstallReply();

        var resultado = reply.Feed("{\"returnValue\":true,\"details\":{\"state\":\"install failed\",\"reason\":\"BAD_IPK\"}}");

        Assert.NotNull(resultado);
        Assert.False(resultado!.Success);
        Assert.Equal("BAD_IPK", resultado.Message);
    }

    [Fact]
    public void Estado_FAILED_com_sufixo_falha()
    {
        var reply = new LunaInstallReply();

        var resultado = reply.Feed("{\"returnValue\":true,\"details\":{\"state\":\"FAILED_X\"}}");

        Assert.NotNull(resultado);
        Assert.False(resultado!.Success);
        Assert.Equal("FAILED_X", resultado.Message);
    }

    [Fact]
    public void returnValue_false_falha_com_errorText()
    {
        var reply = new LunaInstallReply();

        var resultado = reply.Feed("{\"returnValue\":false,\"errorCode\":\"X\",\"errorText\":\"Pacote inválido\"}");

        Assert.NotNull(resultado);
        Assert.False(resultado!.Success);
        Assert.Equal("Pacote inválido", resultado.Message);
    }

    [Fact]
    public void Objeto_partido_em_pedacos_so_decide_quando_fecha()
    {
        var reply = new LunaInstallReply();

        Assert.Null(reply.Feed("{\"returnValue\":true,"));
        Assert.Null(reply.Feed("\"details\":{\"state\":\"install"));
        var resultado = reply.Feed("ing\"}}");

        Assert.Null(resultado);
        resultado = reply.Feed("{\"returnValue\":true,\"details\":{\"state\":\"installed\"}}");
        Assert.NotNull(resultado);
        Assert.True(resultado!.Success);
    }

    [Fact]
    public void Varios_objetos_no_mesmo_pedaco_pegam_o_resultado()
    {
        var reply = new LunaInstallReply();

        var resultado = reply.Feed(
            "{\"returnValue\":true,\"details\":{\"state\":\"installing\"}}\n" +
            "{\"returnValue\":true,\"details\":{\"state\":\"SUCCESS\"}}");

        Assert.NotNull(resultado);
        Assert.True(resultado!.Success);
    }

    [Fact]
    public void Chave_entre_aspas_com_chave_no_texto_nao_confunde_o_objeto()
    {
        var reply = new LunaInstallReply();

        var resultado = reply.Feed("{\"returnValue\":false,\"errorText\":\"chave com } e \\\" dentro\"}");

        Assert.NotNull(resultado);
        Assert.False(resultado!.Success);
        Assert.Equal("chave com } e \" dentro", resultado.Message);
    }
}

public sealed class WebOsInstallerTests : IDisposable
{
    private static readonly byte[] Ipk = Encoding.UTF8.GetBytes("ipk-de-teste");

    private readonly List<IDisposable> _recursos = new();

    public void Dispose()
    {
        foreach (var recurso in _recursos)
            recurso.Dispose();
    }

    [Fact]
    public async Task InstallAsync_key_server_responde_404_gera_KeyServerOff()
    {
        var servidor = Guardar(new FakeHttpServer(404, "nada"));

        var erro = await Assert.ThrowsAsync<WebOsInstallException>(
            () => Instalar(servidor.Port, PortaFechada(), "senha", "app.teste"));

        Assert.Equal(WebOsInstallError.KeyServerOff, erro.Error);
    }

    [Fact]
    public async Task InstallAsync_porta_9991_fechada_gera_KeyServerOff()
    {
        var erro = await Assert.ThrowsAsync<WebOsInstallException>(
            () => Instalar(PortaFechada(), PortaFechada(), "senha", "app.teste"));

        Assert.Equal(WebOsInstallError.KeyServerOff, erro.Error);
    }

    [Fact]
    public async Task InstallAsync_chave_com_passphrase_errada_gera_WrongPassphrase()
    {
        var pem = GerarChavePem("senha-certa");
        var servidor = Guardar(new FakeHttpServer(200, pem));

        var erro = await Assert.ThrowsAsync<WebOsInstallException>(
            () => Instalar(servidor.Port, PortaFechada(), "senha-errada", "app.teste"));

        Assert.Equal(WebOsInstallError.WrongPassphrase, erro.Error);
    }

    [Fact]
    public async Task InstallAsync_chave_certa_com_ssh_fechado_gera_DevModeOff()
    {
        var pem = GerarChavePem("senha-certa");
        var servidor = Guardar(new FakeHttpServer(200, pem));

        var erro = await Assert.ThrowsAsync<WebOsInstallException>(
            () => Instalar(servidor.Port, PortaFechada(), "senha-certa", "app.teste"));

        Assert.Equal(WebOsInstallError.DevModeOff, erro.Error);
    }

    [Fact]
    public async Task InstallAsync_appId_invalido_gera_ArgumentException()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => Instalar(PortaFechada(), PortaFechada(), "senha", "app ruim; rm -rf /"));
    }

    [Fact]
    public async Task InstallAsync_etapa_sem_resposta_gera_Unreachable()
    {
        var servidor = Guardar(new FakeHttpServer(200, "", pendurado: true));

        var erro = await Assert.ThrowsAsync<WebOsInstallException>(
            () => Instalar(servidor.Port, PortaFechada(), "senha", "app.teste", TimeSpan.FromMilliseconds(500)));

        Assert.Equal(WebOsInstallError.Unreachable, erro.Error);
    }

    [Fact]
    public async Task InstallAsync_cancelamento_interrompe_a_etapa()
    {
        var servidor = Guardar(new FakeHttpServer(200, "", pendurado: true));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Instalar(servidor.Port, PortaFechada(), "senha", "app.teste", TimeSpan.FromSeconds(10), cts.Token));
    }

    [Fact]
    public void Chave_gerada_no_teste_e_aberta_pelo_SshNet()
    {
        var pem = GerarChavePem("senha-certa");
        using var fluxo = new MemoryStream(Encoding.UTF8.GetBytes(pem));

        using var chave = new PrivateKeyFile(fluxo, "senha-certa");

        Assert.NotNull(chave);
    }

    [Fact]
    public async Task InstallAsync_key_server_com_mais_de_64_KB_gera_KeyServerOff_sem_baixar_tudo()
    {
        // O servidor manda bytes sem fim: se o cliente baixasse tudo, o teste estouraria o tempo e daria Unreachable.
        var servidor = Guardar(new FakeHttpServer(200, "", corpoInfinito: true));

        var erro = await Assert.ThrowsAsync<WebOsInstallException>(
            () => Instalar(servidor.Port, PortaFechada(), "senha", "app.teste", TimeSpan.FromSeconds(3)));

        Assert.Equal(WebOsInstallError.KeyServerOff, erro.Error);
    }

    [Fact]
    public async Task InstallAsync_cancelado_durante_o_ssh_termina_em_menos_de_3_segundos()
    {
        var pem = GerarChavePem("senha-certa");
        var keyServer = Guardar(new FakeHttpServer(200, pem));
        var ssh = Guardar(new FakeSshBanner());
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var cronometro = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Instalar(keyServer.Port, ssh.Port, "senha-certa", "app.teste", TimeSpan.FromSeconds(10), cts.Token));

        cronometro.Stop();
        Assert.True(cronometro.Elapsed < TimeSpan.FromSeconds(3),
            $"Cancelamento demorou {cronometro.Elapsed.TotalSeconds:F1} s.");
    }

    [Fact]
    public async Task InstallAsync_devolve_a_task_sem_bloquear_o_chamador()
    {
        var servidor = Guardar(new FakeHttpServer(200, "", pendurado: true));
        using var cts = new CancellationTokenSource();
        var cronometro = Stopwatch.StartNew();

        var tarefa = Instalar(servidor.Port, PortaFechada(), "senha", "app.teste", TimeSpan.FromSeconds(10), cts.Token);

        cronometro.Stop();
        Assert.True(cronometro.ElapsedMilliseconds < 500,
            $"A chamada levou {cronometro.ElapsedMilliseconds} ms e bloqueou quem chamou.");
        Assert.False(tarefa.IsCompleted);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tarefa);
    }

    private static Task Instalar(int keyPort, int sshPort, string senha, string appId,
        TimeSpan? tempo = null, CancellationToken ct = default)
    {
        var instalador = new WebOsInstaller(keyPort, sshPort, tempo ?? TimeSpan.FromSeconds(3));
        return instalador.InstallAsync("127.0.0.1", senha, appId, Ipk, null, ct);
    }

    private T Guardar<T>(T recurso) where T : IDisposable
    {
        _recursos.Add(recurso);
        return recurso;
    }

    /// <summary>Porta livre em 127.0.0.1 que, naquele momento, não tem nada escutando.</summary>
    private static int PortaFechada()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var porta = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return porta;
    }

    /// <summary>Gera uma chave RSA cifrada (PKCS#8 PEM) só para o teste.</summary>
    private static string GerarChavePem(string senha)
    {
        using var rsa = RSA.Create(2048);
        var pbe = new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 2048);
        return rsa.ExportEncryptedPkcs8PrivateKeyPem(senha, pbe);
    }

    /// <summary>Porta SSH falsa em 127.0.0.1: manda o banner e depois não responde mais nada.</summary>
    private sealed class FakeSshBanner : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _parar = new();

        public FakeSshBanner()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AceitarAsync();
        }

        public int Port { get; }

        public void Dispose()
        {
            _parar.Cancel();
            _listener.Stop();
            _parar.Dispose();
        }

        private async Task AceitarAsync()
        {
            try
            {
                while (!_parar.IsCancellationRequested)
                {
                    var cliente = await _listener.AcceptTcpClientAsync(_parar.Token);
                    _ = MandarBannerAsync(cliente);
                }
            }
            catch (Exception)
            {
                // servidor parado
            }
        }

        private async Task MandarBannerAsync(TcpClient cliente)
        {
            try
            {
                using (cliente)
                {
                    var rede = cliente.GetStream();
                    await rede.WriteAsync(Encoding.ASCII.GetBytes("SSH-2.0-teste\r\n"), _parar.Token);
                    await Task.Delay(Timeout.Infinite, _parar.Token);
                }
            }
            catch (Exception)
            {
                // conexão encerrada pelo teste
            }
        }
    }

    /// <summary>Servidor HTTP mínimo em 127.0.0.1, só para simular o Key Server da TV.</summary>
    private sealed class FakeHttpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _parar = new();
        private readonly int _status;
        private readonly string _corpo;
        private readonly bool _pendurado;
        private readonly bool _corpoInfinito;

        public FakeHttpServer(int status, string corpo, bool pendurado = false, bool corpoInfinito = false)
        {
            _status = status;
            _corpo = corpo;
            _pendurado = pendurado;
            _corpoInfinito = corpoInfinito;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AceitarAsync();
        }

        public int Port { get; }

        public void Dispose()
        {
            _parar.Cancel();
            _listener.Stop();
            _parar.Dispose();
        }

        private async Task AceitarAsync()
        {
            try
            {
                while (!_parar.IsCancellationRequested)
                {
                    var cliente = await _listener.AcceptTcpClientAsync(_parar.Token);
                    _ = AtenderAsync(cliente);
                }
            }
            catch (Exception)
            {
                // servidor parado
            }
        }

        private async Task AtenderAsync(TcpClient cliente)
        {
            try
            {
                using (cliente)
                {
                    var rede = cliente.GetStream();
                    var buffer = new byte[4096];
                    var pedido = new StringBuilder();
                    while (!pedido.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var lidos = await rede.ReadAsync(buffer, _parar.Token);
                        if (lidos == 0)
                            return;
                        pedido.Append(Encoding.ASCII.GetString(buffer, 0, lidos));
                    }

                    if (_pendurado)
                    {
                        await Task.Delay(Timeout.Infinite, _parar.Token);
                        return;
                    }

                    var corpoBytes = Encoding.UTF8.GetBytes(_corpo);
                    var tamanhoAnunciado = _corpoInfinito ? 1_000_000_000 : corpoBytes.Length;
                    var motivo = _status == 200 ? "OK" : "Not Found";
                    var cabecalho = $"HTTP/1.1 {_status} {motivo}\r\n" +
                                    "Content-Type: text/plain\r\n" +
                                    $"Content-Length: {tamanhoAnunciado}\r\n" +
                                    "Connection: close\r\n\r\n";
                    await rede.WriteAsync(Encoding.ASCII.GetBytes(cabecalho), _parar.Token);
                    if (_corpoInfinito)
                    {
                        // Manda bytes sem parar até o cliente desistir: se o cliente baixasse tudo, nunca terminaria.
                        var bloco = new byte[8192];
                        while (true)
                            await rede.WriteAsync(bloco, _parar.Token);
                    }
                    await rede.WriteAsync(corpoBytes, _parar.Token);
                    await rede.FlushAsync(_parar.Token);
                }
            }
            catch (Exception)
            {
                // conexão encerrada pelo teste
            }
        }
    }
}
