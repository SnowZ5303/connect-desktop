using System.Net;
using System.Net.Sockets;
using ConnectDesktop.Core.Tv;
using Xunit;

namespace ConnectDesktop.Core.Tests;

public sealed class TvDiscoveryTests
{
    [Fact]
    public async Task Probe_com_porta_aberta_devolve_TvInfo()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var discovery = new TvDiscovery(new[] { port }, TimeSpan.FromMilliseconds(500));

            var tv = await discovery.ProbeAsync("127.0.0.1");

            Assert.NotNull(tv);
            Assert.Equal("127.0.0.1", tv!.Host);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Probe_com_porta_fechada_devolve_null()
    {
        // Pega uma porta livre e a fecha: nada escuta nela depois disso.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var discovery = new TvDiscovery(new[] { port }, TimeSpan.FromMilliseconds(500));

        var tv = await discovery.ProbeAsync("127.0.0.1");

        Assert.Null(tv);
    }

    [Fact]
    public async Task Probe_com_entrada_invalida_devolve_null_sem_lancar()
    {
        var discovery = new TvDiscovery();

        var tv = await discovery.ProbeAsync("abc..");

        Assert.Null(tv);
    }
}
