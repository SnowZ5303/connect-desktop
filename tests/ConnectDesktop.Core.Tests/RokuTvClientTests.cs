using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ConnectDesktop.Core.Tv;
using Xunit;

namespace ConnectDesktop.Core.Tests;

public sealed class RokuTvClientTests
{
    private const string BlockedMessage = "O Roku bloqueou o controle pela rede. Na TV: Configurações > Sistema > Configurações avançadas > Controle por apps móveis > Acesso à rede: Ativado/Permissivo.";
    private static readonly TvInfo Tv = new("127.0.0.1", "Roku teste", TvBrand.Roku);

    [Fact]
    public async Task Connect_com_TV_respondendo_200_fica_conectado()
    {
        using var server = new FakeRokuServer();
        server.Respond("/query/device-info", 200, "<device-info></device-info>");
        await using var client = new RokuTvClient(server.BaseUrl);

        var key = await client.ConnectAsync(Tv, null);

        Assert.Equal(TvConnectionState.Connected, client.State);
        Assert.Equal(string.Empty, key);
        Assert.Equal(TvBrand.Roku, client.Brand);
    }

    [Fact]
    public async Task Connect_com_403_lanca_com_a_mensagem_de_acesso_a_rede()
    {
        using var server = new FakeRokuServer();
        server.Respond("/query/device-info", 403, "");
        await using var client = new RokuTvClient(server.BaseUrl);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync(Tv, null));

        Assert.Equal(BlockedMessage, ex.Message);
        Assert.Equal(TvConnectionState.Disconnected, client.State);
    }

    [Fact]
    public async Task Botao_Enter_envia_POST_keypress_Select()
    {
        using var server = new FakeRokuServer();
        server.Respond("/query/device-info", 200, "<device-info></device-info>");
        await using var client = new RokuTvClient(server.BaseUrl);
        await client.ConnectAsync(Tv, null);

        client.Button(TvButton.Enter);

        await server.WaitForPostsAsync(1);
        Assert.Equal("/keypress/Select", server.PostPaths[0]);
    }

    [Fact]
    public async Task Texto_ab_espaco_envia_Lit_a_Lit_espaco_e_Lit_b_em_ordem()
    {
        using var server = new FakeRokuServer();
        server.Respond("/query/device-info", 200, "<device-info></device-info>");
        await using var client = new RokuTvClient(server.BaseUrl);
        await client.ConnectAsync(Tv, null);

        await client.InsertTextAsync("a b");

        await server.WaitForPostsAsync(3);
        Assert.Equal(new[] { "/keypress/Lit_a", "/keypress/Lit_%20", "/keypress/Lit_b" }, server.PostPaths);
    }

    [Fact]
    public async Task ListAppsAsync_faz_parse_do_XML_de_query_apps()
    {
        using var server = new FakeRokuServer();
        server.Respond("/query/device-info", 200, "<device-info></device-info>");
        server.Respond("/query/apps", 200,
            "<apps><app id=\"12\" type=\"appl\" version=\"1.0.0\">Netflix</app><app id=\"13\" type=\"appl\">YouTube</app></apps>");
        await using var client = new RokuTvClient(server.BaseUrl);
        await client.ConnectAsync(Tv, null);

        var apps = await client.ListAppsAsync();

        Assert.Equal(2, apps.Count);
        Assert.Equal(new TvApp("12", "Netflix"), apps[0]);
        Assert.Equal(new TvApp("13", "YouTube"), apps[1]);
    }

    /// <summary>Servidor HTTP de teste (HttpListener em 127.0.0.1, porta livre) que registra as requisições.</summary>
    private sealed class FakeRokuServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly ConcurrentDictionary<string, (int Status, string Body)> _routes = new();
        private readonly ConcurrentQueue<(string Method, string Path)> _requests = new();
        private readonly Task _loop;

        public FakeRokuServer()
        {
            BaseUrl = $"http://127.0.0.1:{FreePort()}";
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();
            _loop = Task.Run(LoopAsync);
        }

        public string BaseUrl { get; }

        public void Respond(string path, int status, string body) => _routes[path] = (status, body);

        /// <summary>Caminhos dos POSTs recebidos, na ordem de chegada.</summary>
        public IReadOnlyList<string> PostPaths => _requests.Where(r => r.Method == "POST").Select(r => r.Path).ToList();

        /// <summary>Espera (até 3 s) chegarem pelo menos <paramref name="count"/> POSTs.</summary>
        public async Task WaitForPostsAsync(int count)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
            while (PostPaths.Count < count && DateTime.UtcNow < deadline)
                await Task.Delay(20);
        }

        private async Task LoopAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception)
                {
                    return; // Servidor parado.
                }

                var path = context.Request.Url!.AbsolutePath;
                _requests.Enqueue((context.Request.HttpMethod, path));
                var (status, body) = _routes.TryGetValue(path, out var route) ? route : (404, string.Empty);
                var bytes = Encoding.UTF8.GetBytes(body);
                context.Response.StatusCode = status;
                context.Response.ContentLength64 = bytes.Length;
                context.Response.OutputStream.Write(bytes, 0, bytes.Length);
                context.Response.Close();
            }
        }

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        public void Dispose()
        {
            _listener.Stop();
            _listener.Close();
        }
    }
}
