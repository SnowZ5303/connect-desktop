using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using ConnectDesktop.Core.Tv;
using ConnectDesktop.Core.Tv.AndroidTv;
using Xunit;

namespace ConnectDesktop.Core.Tests;

public sealed class AndroidTvClientTests
{
    [Fact]
    public async Task Conecta_com_credencial_responde_ao_controle_e_envia_tecla()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var serverCert = AndroidTvPairing.ImportCredential(AndroidTvPairing.CreateCredential());
        using var listener = Listen();
        var remote = RunFakeRemoteAsync(listener, serverCert, 1, cts.Token);
        await using var client = new AndroidTvClient(1, Port(listener));

        var credential = AndroidTvPairing.CreateCredential();
        var key = await client.ConnectAsync(new TvInfo("127.0.0.1", "TV de teste", TvBrand.AndroidTv), credential, cts.Token);

        Assert.Equal(credential, key);
        Assert.Equal(TvConnectionState.Connected, client.State);
        Assert.Equal(TvCapabilities.Remote | TvCapabilities.Text | TvCapabilities.OpenUrl | TvCapabilities.Power, client.Capabilities);

        client.Button(TvButton.Enter);
        var keys = await remote;
        Assert.Equal(new[] { (23, 3) }, keys);
    }

    [Fact]
    public async Task Texto_sem_adb_vira_teclas_com_shift_para_maiusculas()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var serverCert = AndroidTvPairing.ImportCredential(AndroidTvPairing.CreateCredential());
        using var listener = Listen();
        var remote = RunFakeRemoteAsync(listener, serverCert, 4, cts.Token);
        await using var client = new AndroidTvClient(1, Port(listener));
        await client.ConnectAsync(new TvInfo("127.0.0.1", "TV de teste", TvBrand.AndroidTv), AndroidTvPairing.CreateCredential(), cts.Token);

        await client.InsertTextAsync("A1");

        var keys = await remote;
        Assert.Equal(new[] { (59, 1), (29, 3), (59, 2), (8, 3) }, keys);
    }

    [Fact]
    public async Task Falha_de_tls_com_credencial_salva_lanca_erro()
    {
        using var listener = Listen();
        var accept = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync();
        });
        await using var client = new AndroidTvClient(1, Port(listener));

        await Assert.ThrowsAnyAsync<Exception>(() =>
            client.ConnectAsync(new TvInfo("127.0.0.1", "TV de teste", TvBrand.AndroidTv), AndroidTvPairing.CreateCredential()));
        await accept;
    }

    [Fact]
    public async Task Pareamento_com_codigo_correto_conecta_e_devolve_credencial()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var serverCert = AndroidTvPairing.ImportCredential(AndroidTvPairing.CreateCredential());
        using var pairListener = Listen();
        using var remoteListener = Listen();
        var clientCertTcs = new TaskCompletionSource<X509Certificate2>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pairing = RunFakePairingAsync(pairListener, serverCert, clientCertTcs, cts.Token);
        var remote = RunFakeRemoteAsync(remoteListener, serverCert, 0, cts.Token);
        await using var client = new AndroidTvClient(Port(pairListener), Port(remoteListener));

        var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.StateChanged += state =>
        {
            if (state == TvConnectionState.WaitingForCode)
                waiting.TrySetResult(true);
        };
        var connect = client.ConnectAsync(new TvInfo("127.0.0.1", "TV de teste", TvBrand.AndroidTv), null, cts.Token);

        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var clientCert = await clientCertTcs.Task.WaitAsync(TimeSpan.FromSeconds(20));
        // O código certo tem o primeiro byte do segredo e os 4 últimos dígitos "0000" (mesmo sufixo usado no cálculo).
        var hash = AndroidTvPairing.ComputeSecret(clientCert, serverCert, "000000");
        var wrongCode = (hash[0] ^ 0x01).ToString("X2") + "0000";
        var rightCode = hash[0].ToString("X2") + "0000";

        Assert.False(await client.SubmitPairingCodeAsync(wrongCode));
        Assert.Equal(TvConnectionState.WaitingForCode, client.State);
        Assert.True(await client.SubmitPairingCodeAsync(rightCode));

        var credential = await connect;
        Assert.False(string.IsNullOrEmpty(credential));
        Assert.Equal(TvConnectionState.Connected, client.State);
        await pairing;
        Assert.Empty(await remote);
    }

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    private static SslServerAuthenticationOptions ServerOptions(X509Certificate2 serverCert) => new()
    {
        ServerCertificate = serverCert,
        ClientCertificateRequired = true,
        RemoteCertificateValidationCallback = (_, _, _, _) => true,
    };

    private static byte[] Outer(int field, ProtoWriter body) =>
        new ProtoWriter().WriteInt32(1, 2).WriteInt32(2, 200).WriteMessage(field, body).ToArray();

    private static async Task<ProtoMessage> ReadAsync(Stream stream, CancellationToken ct) =>
        ProtoMessage.Parse(await AndroidTvProto.ReadLengthPrefixedAsync(stream, ct));

    private static async Task SendAsync(Stream stream, byte[] message, CancellationToken ct)
    {
        await stream.WriteAsync(AndroidTvProto.WithLengthPrefix(message), ct);
        await stream.FlushAsync(ct);
    }

    /// <summary>TV falsa do pareamento: responde request, options e configuration, e aceita o segredo com status 200.</summary>
    private static async Task RunFakePairingAsync(TcpListener listener, X509Certificate2 serverCert,
        TaskCompletionSource<X509Certificate2> clientCert, CancellationToken ct)
    {
        using var tcp = await listener.AcceptTcpClientAsync(ct);
        using var ssl = new SslStream(tcp.GetStream(), false);
        await ssl.AuthenticateAsServerAsync(ServerOptions(serverCert), ct);
        clientCert.TrySetResult(new X509Certificate2(ssl.RemoteCertificate!));

        Assert.NotNull((await ReadAsync(ssl, ct)).Message(AndroidTvPairing.FieldPairingRequest));
        await SendAsync(ssl, Outer(AndroidTvPairing.FieldPairingRequestAck, new ProtoWriter().WriteString(1, "TV de teste")), ct);

        Assert.NotNull((await ReadAsync(ssl, ct)).Message(AndroidTvPairing.FieldOptions));
        await SendAsync(ssl, Outer(AndroidTvPairing.FieldOptions, new ProtoWriter()), ct);

        Assert.NotNull((await ReadAsync(ssl, ct)).Message(AndroidTvPairing.FieldConfiguration));
        await SendAsync(ssl, Outer(AndroidTvPairing.FieldConfigurationAck, new ProtoWriter()), ct);

        var secret = (await ReadAsync(ssl, ct)).Message(AndroidTvPairing.FieldSecret)?.Bytes(1);
        Assert.NotNull(secret);
        await SendAsync(ssl, Outer(AndroidTvPairing.FieldSecretAck, new ProtoWriter().WriteBytes(1, secret!)), ct);
    }

    /// <summary>
    /// TV falsa do controle: manda remote_configure, depois remote_set_active, pede ping e lê as teclas.
    /// Devolve (keycode, direction) de cada remote_key_inject recebido.
    /// </summary>
    private static async Task<List<(int Key, int Direction)>> RunFakeRemoteAsync(TcpListener listener, X509Certificate2 serverCert, int keyCount, CancellationToken ct)
    {
        using var tcp = await listener.AcceptTcpClientAsync(ct);
        using var ssl = new SslStream(tcp.GetStream(), false);
        await ssl.AuthenticateAsServerAsync(ServerOptions(serverCert), ct);

        // 1. A TV manda remote_configure; o cliente responde com o seu remote_configure.
        await SendAsync(ssl, new ProtoWriter().WriteMessage(1, new ProtoWriter().WriteInt32(1, 622)).ToArray(), ct);
        Assert.NotNull((await ReadAsync(ssl, ct)).Message(1));

        // 2. A TV manda remote_set_active; o cliente responde com remote_set_active.
        await SendAsync(ssl, new ProtoWriter().WriteMessage(2, new ProtoWriter().WriteInt32(1, 622)).ToArray(), ct);
        Assert.NotNull((await ReadAsync(ssl, ct)).Message(2));

        // 3. Ping: o cliente responde com ping_response do mesmo val1.
        await SendAsync(ssl, new ProtoWriter().WriteMessage(8, new ProtoWriter().WriteInt32(1, 42)).ToArray(), ct);
        Assert.Equal(42, (await ReadAsync(ssl, ct)).Message(9)?.Int32(1));

        // 4. Teclas enviadas pelo cliente.
        var keys = new List<(int Key, int Direction)>();
        for (int i = 0; i < keyCount; i++)
        {
            var inject = (await ReadAsync(ssl, ct)).Message(10);
            Assert.NotNull(inject);
            keys.Add((inject!.Int32(1)!.Value, inject.Int32(2)!.Value));
        }
        return keys;
    }
}
