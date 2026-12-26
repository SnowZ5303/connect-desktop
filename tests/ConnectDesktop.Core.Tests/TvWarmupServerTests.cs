using System.Net;
using System.Net.Sockets;
using System.Text;
using ConnectDesktop.Core.Cast;
using Xunit;

namespace ConnectDesktop.Core.Tests;

public sealed class TvWarmupServerTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ShortDuration = TimeSpan.FromMilliseconds(300);

    [Fact]
    public async Task Rota_raiz_devolve_pagina_com_status()
    {
        await using var server = new TvWarmupServer();
        await server.StartAsync(0, TimeSpan.FromSeconds(10), null);

        string response = await HttpGetAsync(server.Port, "/");

        Assert.StartsWith("HTTP/1.1 200 OK", response, StringComparison.Ordinal);
        Assert.Contains("/status", response, StringComparison.Ordinal);
        Assert.Contains("Cache-Control: no-store", response, StringComparison.Ordinal);
        Assert.Contains("Connection: close", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Status_mostra_running_e_tempo_restante_plausivel()
    {
        await using var server = new TvWarmupServer();
        await server.StartAsync(0, TimeSpan.FromSeconds(2), null);

        string response = await HttpGetAsync(server.Port, "/status");
        string body = BodyOf(response);

        Assert.StartsWith("HTTP/1.1 200 OK", response, StringComparison.Ordinal);
        Assert.Contains("\"running\":true", body, StringComparison.Ordinal);
        Assert.Contains("\"remaining\":", body, StringComparison.Ordinal);
        int remaining = ReadRemaining(body);
        Assert.InRange(remaining, 1, 2);
    }

    [Fact]
    public async Task Fim_do_tempo_dispara_finished_uma_vez_e_para()
    {
        await using var server = new TvWarmupServer();
        int count = 0;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Finished += () =>
        {
            Interlocked.Increment(ref count);
            finished.TrySetResult();
        };

        await server.StartAsync(0, ShortDuration, null);
        await finished.Task.WaitAsync(WaitLimit);
        await Task.Delay(600);

        Assert.Equal(1, Volatile.Read(ref count));
        Assert.False(server.IsRunning);
        Assert.Equal(TimeSpan.Zero, server.Remaining);
    }

    [Fact]
    public async Task Status_depois_do_fim_diz_que_nao_esta_rodando()
    {
        await using var server = new TvWarmupServer();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Finished += () => finished.TrySetResult();
        await server.StartAsync(0, ShortDuration, null);
        await finished.Task.WaitAsync(WaitLimit);

        string body = BodyOf(await HttpGetAsync(server.Port, "/status"));

        Assert.Contains("\"running\":false", body, StringComparison.Ordinal);
        Assert.Contains("\"remaining\":0", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Assinante_que_lanca_excecao_nao_derruba_o_aviso_aos_outros()
    {
        await using var server = new TvWarmupServer();
        int count = 0;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Finished += () => throw new InvalidOperationException("falha de teste");
        server.Finished += () =>
        {
            Interlocked.Increment(ref count);
            finished.TrySetResult();
        };

        await server.StartAsync(0, ShortDuration, null);
        await finished.Task.WaitAsync(WaitLimit);

        Assert.Equal(1, Volatile.Read(ref count));
    }

    [Fact]
    public async Task StopAsync_nao_dispara_finished()
    {
        await using var server = new TvWarmupServer();
        int count = 0;
        server.Finished += () => Interlocked.Increment(ref count);

        await server.StartAsync(0, ShortDuration, null);
        await server.StopAsync();
        await Task.Delay(600);

        Assert.Equal(0, Volatile.Read(ref count));
        Assert.False(server.IsRunning);
        Assert.Equal(TimeSpan.Zero, server.Remaining);
    }

    [Fact]
    public async Task Duracao_acima_do_maximo_e_limitada()
    {
        await using var server = new TvWarmupServer();

        await server.StartAsync(0, TimeSpan.FromHours(2), null);

        Assert.True(server.IsRunning);
        Assert.True(server.Remaining <= TvWarmupServer.MaxDuration);
        Assert.True(server.Remaining > TvWarmupServer.MaxDuration - TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Duracao_zero_ou_negativa_lanca()
    {
        await using var server = new TvWarmupServer();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await server.StartAsync(0, TimeSpan.Zero, null));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await server.StartAsync(0, TimeSpan.FromSeconds(-1), null));
    }

    [Fact]
    public async Task Rota_desconhecida_devolve_404()
    {
        await using var server = new TvWarmupServer();
        await server.StartAsync(0, TimeSpan.FromSeconds(10), null);

        string response = await HttpGetAsync(server.Port, "/nada");

        Assert.StartsWith("HTTP/1.1 404 Not Found", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Query_string_e_ignorada_na_rota()
    {
        await using var server = new TvWarmupServer();
        await server.StartAsync(0, TimeSpan.FromSeconds(10), null);

        string response = await HttpGetAsync(server.Port, "/status?x=1");

        Assert.StartsWith("HTTP/1.1 200 OK", response, StringComparison.Ordinal);
        Assert.Contains("\"running\":true", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ip_nao_permitido_e_recusado()
    {
        await using var server = new TvWarmupServer();
        await server.StartAsync(0, TimeSpan.FromSeconds(10), IPAddress.Parse("10.255.255.1"));

        int received = await RawGetAsync(server.Port, "/status");

        Assert.Equal(0, received);
    }

    [Fact]
    public async Task Loopback_mapeado_ipv6_e_aceito()
    {
        await using var server = new TvWarmupServer();
        await server.StartAsync(0, TimeSpan.FromSeconds(10), IPAddress.Parse("::ffff:127.0.0.1"));

        string response = await HttpGetAsync(server.Port, "/status");

        Assert.StartsWith("HTTP/1.1 200 OK", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pode_reiniciar_depois_de_parar()
    {
        await using var server = new TvWarmupServer();
        await server.StartAsync(0, TimeSpan.FromSeconds(10), null);
        await server.StopAsync();

        await server.StartAsync(0, TimeSpan.FromSeconds(10), null);

        Assert.True(server.IsRunning);
        string response = await HttpGetAsync(server.Port, "/status");
        Assert.Contains("\"running\":true", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pode_reiniciar_durante_a_folga_sem_derrubar_o_novo()
    {
        await using var server = new TvWarmupServer();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Finished += () => finished.TrySetResult();
        await server.StartAsync(0, ShortDuration, null);
        await finished.Task.WaitAsync(WaitLimit);

        // Ainda dentro da folga de 5 s: o servidor antigo continua no ar até o fim dela.
        await server.StartAsync(0, TimeSpan.FromSeconds(30), null);
        Assert.True(server.IsRunning);

        // Espera a folga antiga acabar; o servidor novo tem que continuar atendendo.
        await Task.Delay(TimeSpan.FromSeconds(5.5));

        Assert.True(server.IsRunning);
        string response = await HttpGetAsync(server.Port, "/status");
        Assert.Contains("\"running\":true", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Porta_ocupada_lanca_e_start_com_porta_zero_depois_funciona()
    {
        using var blocker = new TcpListener(IPAddress.Any, 0);
        blocker.Start();
        int busy = ((IPEndPoint)blocker.LocalEndpoint).Port;
        try
        {
            await using var server = new TvWarmupServer();

            await Assert.ThrowsAnyAsync<SocketException>(async () =>
                await server.StartAsync(busy, TimeSpan.FromSeconds(10), null));
            Assert.False(server.IsRunning);

            await server.StartAsync(0, TimeSpan.FromSeconds(10), null);
            Assert.True(server.IsRunning);
            string response = await HttpGetAsync(server.Port, "/status");
            Assert.Contains("\"running\":true", response, StringComparison.Ordinal);
        }
        finally
        {
            blocker.Stop();
        }
    }

    [Fact]
    public async Task Cancelar_o_token_para_o_servidor_sem_disparar_finished()
    {
        await using var server = new TvWarmupServer();
        int count = 0;
        server.Finished += () => Interlocked.Increment(ref count);
        using var cts = new CancellationTokenSource();

        await server.StartAsync(0, ShortDuration, null, cts.Token);
        int port = server.Port;
        cts.Cancel();
        await Task.Delay(600);

        Assert.Equal(0, Volatile.Read(ref count));
        Assert.False(server.IsRunning);
        await Assert.ThrowsAnyAsync<SocketException>(() => ConnectAsync(port));
    }

    [Fact]
    public async Task Token_ja_cancelado_nao_deixa_servidor_rodando()
    {
        await using var server = new TvWarmupServer();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await server.StartAsync(0, TimeSpan.FromSeconds(10), null, cts.Token);

        Assert.False(server.IsRunning);
        Assert.Equal(0, server.Port);

        await server.StartAsync(0, TimeSpan.FromSeconds(10), null);
        Assert.True(server.IsRunning);
    }

    [Fact]
    public async Task StopAsync_duas_vezes_nao_lanca()
    {
        await using var server = new TvWarmupServer();
        await server.StartAsync(0, TimeSpan.FromSeconds(10), null);

        await server.StopAsync();
        await server.StopAsync();

        Assert.False(server.IsRunning);
    }

    [Fact]
    public async Task Requisicao_com_cabecalho_maior_que_8_kb_nao_recebe_200()
    {
        await using var server = new TvWarmupServer();
        await server.StartAsync(0, TimeSpan.FromSeconds(10), null);
        string padding = new string('a', 9000);

        string response = await HttpRawAsync(server.Port,
            $"GET /status HTTP/1.1\r\nHost: 127.0.0.1\r\nX-Pad: {padding}\r\nConnection: close\r\n\r\n");

        Assert.DoesNotContain("HTTP/1.1 200 OK", response, StringComparison.Ordinal);
    }

    private static async Task ConnectAsync(int port)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
    }

    /// <summary>Envia o texto cru e lê até o servidor fechar; devolve o que chegou (vazio se nada).</summary>
    private static async Task<string> HttpRawAsync(int port, string raw)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using NetworkStream stream = client.GetStream();
        try
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(raw));
        }
        catch (IOException)
        {
            return string.Empty;
        }

        using var buffer = new MemoryStream();
        byte[] chunk = new byte[4096];
        using var cts = new CancellationTokenSource(WaitLimit);
        try
        {
            while (true)
            {
                int n = await stream.ReadAsync(chunk, cts.Token);
                if (n <= 0) break;
                buffer.Write(chunk, 0, n);
            }
        }
        catch (IOException)
        {
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static async Task<string> HttpGetAsync(int port, string path)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using NetworkStream stream = client.GetStream();
        byte[] request = Encoding.ASCII.GetBytes(
            $"GET {path} HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(request);

        using var buffer = new MemoryStream();
        byte[] chunk = new byte[4096];
        using var cts = new CancellationTokenSource(WaitLimit);
        while (true)
        {
            int n = await stream.ReadAsync(chunk, cts.Token);
            if (n <= 0) break;
            buffer.Write(chunk, 0, n);
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>Lê a conexão sem esperar resposta; devolve quantos bytes o servidor mandou (0 = fechou sem responder).</summary>
    private static async Task<int> RawGetAsync(int port, string path)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using NetworkStream stream = client.GetStream();
        byte[] request = Encoding.ASCII.GetBytes(
            $"GET {path} HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
        try
        {
            await stream.WriteAsync(request);
        }
        catch (IOException)
        {
            return 0;
        }

        int total = 0;
        byte[] chunk = new byte[4096];
        using var cts = new CancellationTokenSource(WaitLimit);
        try
        {
            while (true)
            {
                int n = await stream.ReadAsync(chunk, cts.Token);
                if (n <= 0) break;
                total += n;
            }
        }
        catch (IOException)
        {
        }
        return total;
    }

    private static string BodyOf(string response)
    {
        int split = response.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return split < 0 ? string.Empty : response[(split + 4)..];
    }

    private static int ReadRemaining(string json)
    {
        int idx = json.IndexOf("\"remaining\":", StringComparison.Ordinal) + "\"remaining\":".Length;
        int end = idx;
        while (end < json.Length && char.IsDigit(json[end])) end++;
        return int.Parse(json[idx..end]);
    }
}
