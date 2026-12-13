// Dono: g16. Testes do cliente ADB contra um servidor ADB falso local (handshake RSA, shell, streams e captura).
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using ConnectDesktop.Core.Tv.AndroidTv;
using Xunit;

namespace ConnectDesktop.Core.Tests;

public sealed class AdbClientTests
{
    private enum AuthMode
    {
        /// <summary>A assinatura do token é aceita direto.</summary>
        AcceptSignature,

        /// <summary>A chave é desconhecida: a assinatura é recusada e o cliente precisa enviar a chave pública.</summary>
        RequireKey,
    }

    /// <summary>Servidor ADB falso: faz o handshake e responde os serviços pedidos a partir de um dicionário.</summary>
    private sealed class FakeAdbServer : IAsyncDisposable
    {
        private const uint RemoteId = 7;
        private const string FloodService = "exec:flood";
        private const int FloodBlocks = 300; // acima da fila de 256 blocos por stream
        private readonly TcpListener _listener;
        private readonly RSA _trusted;
        private readonly AuthMode _mode;
        private readonly Dictionary<string, byte[]> _services;
        private readonly Task _run;

        public FakeAdbServer(RSA trusted, AuthMode mode, Dictionary<string, byte[]> services)
        {
            _trusted = trusted;
            _mode = mode;
            _services = services;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _run = Task.Run(RunAsync);
        }

        public int Port { get; }

        private async Task RunAsync()
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync();
                using var net = client.GetStream();

                var cnxn = await AdbProtocol.ReadMessageAsync(net);
                Assert.Equal(AdbProtocol.Cnxn, cnxn.Command);
                Assert.StartsWith("host::", Encoding.UTF8.GetString(cnxn.Data));

                var token = RandomNumberGenerator.GetBytes(20);
                await SendAsync(net, new AdbMessage(AdbProtocol.Auth, AdbProtocol.AuthToken, 0, token));
                var reply = await AdbProtocol.ReadMessageAsync(net);
                Assert.Equal(AdbProtocol.Auth, reply.Command);
                Assert.Equal(AdbProtocol.AuthSignature, reply.Arg0);

                if (_mode == AuthMode.AcceptSignature)
                {
                    Assert.True(_trusted.VerifyHash(token, reply.Data, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1));
                }
                else
                {
                    // Assinatura recusada pela TV: novo token, e o cliente deve mandar a chave pública.
                    await SendAsync(net, new AdbMessage(AdbProtocol.Auth, AdbProtocol.AuthToken, 0, RandomNumberGenerator.GetBytes(20)));
                    var key = await AdbProtocol.ReadMessageAsync(net);
                    Assert.Equal(AdbProtocol.Auth, key.Command);
                    Assert.Equal(AdbProtocol.AuthRsaPublicKey, key.Arg0);
                    var text = Encoding.UTF8.GetString(key.Data).TrimEnd('\0');
                    var parts = text.Split(' ');
                    Assert.Equal("ConnectDesktop", parts[1]);
                    var raw = Convert.FromBase64String(parts[0]);
                    Assert.Equal(524, raw.Length);
                    var expected = new BigInteger(_trusted.ExportParameters(false).Modulus!, isUnsigned: true, isBigEndian: true);
                    Assert.Equal(expected, new BigInteger(raw.AsSpan(8, 256), isUnsigned: true, isBigEndian: false));
                }

                await SendAsync(net, new AdbMessage(AdbProtocol.Cnxn, AdbProtocol.Version, AdbProtocol.MaxData,
                    Encoding.UTF8.GetBytes("device::features=shell_v2\0")));

                // Atende os OPEN; OKAY e CLSE do cliente são só consumidos.
                while (true)
                {
                    var msg = await AdbProtocol.ReadMessageAsync(net);
                    if (msg.Command != AdbProtocol.Open)
                        continue;

                    var service = Encoding.UTF8.GetString(msg.Data).TrimEnd('\0');
                    if (service == FloodService)
                    {
                        // Muitos blocos seguidos, sem fim: enche a fila do cliente se ninguém ler.
                        await SendAsync(net, new AdbMessage(AdbProtocol.Okay, RemoteId, msg.Arg0, Array.Empty<byte>()));
                        for (int i = 0; i < FloodBlocks; i++)
                            await SendAsync(net, new AdbMessage(AdbProtocol.Wrte, RemoteId, msg.Arg0, new byte[] { (byte)'x' }));
                    }
                    else if (_services.TryGetValue(service, out var payload))
                    {
                        await SendAsync(net, new AdbMessage(AdbProtocol.Okay, RemoteId, msg.Arg0, Array.Empty<byte>()));
                        await SendAsync(net, new AdbMessage(AdbProtocol.Wrte, RemoteId, msg.Arg0, payload));
                        await SendAsync(net, new AdbMessage(AdbProtocol.Clse, RemoteId, msg.Arg0, Array.Empty<byte>()));
                    }
                    else
                    {
                        await SendAsync(net, new AdbMessage(AdbProtocol.Clse, 0, msg.Arg0, Array.Empty<byte>()));
                    }
                }
            }
            catch (IOException)
            {
                // Cliente fechou a conexão.
            }
            catch (SocketException)
            {
                // Listener parado antes de o cliente conectar.
            }
            catch (ObjectDisposedException)
            {
                // Listener parado antes de o cliente conectar.
            }
        }

        private static async Task SendAsync(Stream net, AdbMessage message)
        {
            await net.WriteAsync(AdbProtocol.Encode(message));
            await net.FlushAsync();
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            await _run;
        }
    }

    private static readonly byte[] PngHeader = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };

    [Fact]
    public async Task TryConnectAsync_AceitaAssinatura_EShellDevolveSaida()
    {
        using var key = RSA.Create(2048);
        var services = new Dictionary<string, byte[]> { ["shell:echo oi"] = Encoding.UTF8.GetBytes("oi\n") };
        await using var server = new FakeAdbServer(key, AuthMode.AcceptSignature, services);

        await using var adb = await AdbClient.TryConnectAsync("127.0.0.1", server.Port, key);

        Assert.NotNull(adb);
        Assert.True(adb!.IsConnected);
        Assert.Equal("oi\n", await adb.ShellAsync("echo oi"));
    }

    [Fact]
    public async Task TryConnectAsync_ChaveDesconhecida_EnviaChavePublica_EConecta()
    {
        using var key = RSA.Create(2048);
        var services = new Dictionary<string, byte[]> { ["shell:echo oi"] = Encoding.UTF8.GetBytes("oi\n") };
        await using var server = new FakeAdbServer(key, AuthMode.RequireKey, services);

        await using var adb = await AdbClient.TryConnectAsync("127.0.0.1", server.Port, key);

        Assert.NotNull(adb);
        Assert.Equal("oi\n", await adb.ShellAsync("echo oi"));
    }

    [Fact]
    public async Task OpenStreamAsync_ServicoRecusado_LancaIOException()
    {
        using var key = RSA.Create(2048);
        await using var server = new FakeAdbServer(key, AuthMode.AcceptSignature, new Dictionary<string, byte[]>());
        await using var adb = await AdbClient.TryConnectAsync("127.0.0.1", server.Port, key);
        Assert.NotNull(adb);

        await Assert.ThrowsAsync<IOException>(() => adb!.OpenStreamAsync("exec:nao-existe"));
    }

    [Fact]
    public async Task TryConnectAsync_PortaFechada_RetornaNull()
    {
        using var key = RSA.Create(2048);
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var adb = await AdbClient.TryConnectAsync("127.0.0.1", port, key);

        Assert.Null(adb);
    }

    [Fact]
    public async Task ShellAsync_ComStreamCheioSemLeitura_TerminaEmMenosDe4s()
    {
        using var key = RSA.Create(2048);
        var services = new Dictionary<string, byte[]> { ["shell:echo oi"] = Encoding.UTF8.GetBytes("oi\n") };
        await using var server = new FakeAdbServer(key, AuthMode.AcceptSignature, services);
        await using var adb = await AdbClient.TryConnectAsync("127.0.0.1", server.Port, key);
        Assert.NotNull(adb);

        // Stream que enche e ninguém lê: o cliente deve fechá-lo após 2 s sem travar o shell paralelo.
        await using Stream flood = await adb!.OpenStreamAsync("exec:flood");
        var watch = Stopwatch.StartNew();
        var output = await adb.ShellAsync("echo oi");
        watch.Stop();

        Assert.Equal("oi\n", output);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"ShellAsync demorou {watch.Elapsed.TotalSeconds:F1} s");
    }

    [Fact]
    public async Task TryConnectAsync_ChaveRsaInvalida_RetornaNullSemLancar()
    {
        // RSA de 1024 bits: a chave pública no formato Android (2048 bits) não pode ser gerada.
        using var weakKey = RSA.Create(1024);
        await using var server = new FakeAdbServer(weakKey, AuthMode.RequireKey, new Dictionary<string, byte[]>());

        var adb = await AdbClient.TryConnectAsync("127.0.0.1", server.Port, weakKey);

        Assert.Null(adb);
    }

    [Fact]
    public async Task TryConnectAsync_ChaveNula_RetornaNullSemLancar()
    {
        var adb = await AdbClient.TryConnectAsync("127.0.0.1", 1, null!);

        Assert.Null(adb);
    }

    [Fact]
    public async Task AdbScreenCapture_SemFfmpeg_UsaScreencapEDevolvePng()
    {
        using var key = RSA.Create(2048);
        var services = new Dictionary<string, byte[]> { ["exec:screencap -p"] = PngHeader };
        await using var server = new FakeAdbServer(key, AuthMode.AcceptSignature, services);
        await using var adb = await AdbClient.TryConnectAsync("127.0.0.1", server.Port, key);
        Assert.NotNull(adb);

        await using var capture = new AdbScreenCapture(adb!, null);
        var image = await capture.GetLatestJpegAsync();

        Assert.Equal(PngHeader, image);
    }
}
