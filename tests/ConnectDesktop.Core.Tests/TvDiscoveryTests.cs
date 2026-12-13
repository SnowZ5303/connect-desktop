using System.Collections.Generic;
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
            var discovery = new TvDiscovery(new Dictionary<int, TvBrand> { [port] = TvBrand.LgWebOs }, TimeSpan.FromMilliseconds(500));

            var tv = await discovery.ProbeAsync("127.0.0.1");

            Assert.NotNull(tv);
            Assert.Equal("127.0.0.1", tv!.Host);
            Assert.Equal(TvBrand.LgWebOs, tv.Brand);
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

        var discovery = new TvDiscovery(new Dictionary<int, TvBrand> { [port] = TvBrand.LgWebOs }, TimeSpan.FromMilliseconds(500));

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

    [Fact]
    public void Marca_com_portas_de_todas_as_marcas_segue_a_preferencia_LG()
    {
        var brand = TvDiscovery.DecideBrand(new[] { 3001, 8060, 6466 }, TvDiscovery.DefaultBrandByPort);

        Assert.Equal(TvBrand.LgWebOs, brand);
    }

    [Fact]
    public void Marca_Samsung_vence_Roku_e_Android_TV()
    {
        var brand = TvDiscovery.DecideBrand(new[] { 8001, 8060, 6466 }, TvDiscovery.DefaultBrandByPort);

        Assert.Equal(TvBrand.SamsungTizen, brand);
    }

    [Fact]
    public void Marca_Roku_vence_Android_TV()
    {
        var brand = TvDiscovery.DecideBrand(new[] { 8060, 6467 }, TvDiscovery.DefaultBrandByPort);

        Assert.Equal(TvBrand.Roku, brand);
    }

    [Fact]
    public void Marca_Android_TV_com_portas_6466_ou_6467()
    {
        Assert.Equal(TvBrand.AndroidTv, TvDiscovery.DecideBrand(new[] { 6466 }, TvDiscovery.DefaultBrandByPort));
        Assert.Equal(TvBrand.AndroidTv, TvDiscovery.DecideBrand(new[] { 6467 }, TvDiscovery.DefaultBrandByPort));
    }

    [Fact]
    public void Sem_portas_conhecidas_nao_ha_marca()
    {
        Assert.Null(TvDiscovery.DecideBrand(Array.Empty<int>(), TvDiscovery.DefaultBrandByPort));
        Assert.Null(TvDiscovery.DecideBrand(new[] { 22, 80 }, TvDiscovery.DefaultBrandByPort));
    }

    [Fact]
    public void Nome_Samsung_vem_de_device_name()
    {
        const string json = "{\"device\":{\"name\":\"Samsung Sala\",\"modelName\":\"QN90\"},\"id\":\"uuid\",\"type\":\"Samsung SmartTV\",\"version\":\"2.0.0\"}";

        var (confirmed, name) = TvDiscovery.ParseSamsungInfo(json);

        Assert.True(confirmed);
        Assert.Equal("Samsung Sala", name);
    }

    [Fact]
    public void Samsung_nao_confirma_com_outro_tipo_de_JSON()
    {
        var (confirmed, name) = TvDiscovery.ParseSamsungInfo("{\"type\":\"Outro aparelho\",\"device\":{\"name\":\"X\"}}");

        Assert.False(confirmed);
        Assert.Null(name);
    }

    [Fact]
    public void Samsung_nao_confirma_com_texto_invalido()
    {
        var (confirmed, name) = TvDiscovery.ParseSamsungInfo("<html>nao e json</html>");

        Assert.False(confirmed);
        Assert.Null(name);
    }

    [Fact]
    public void Nome_Roku_prefere_user_device_name()
    {
        const string xml = "<device-info><model-name>7000X</model-name><friendly-device-name>TV da Sala</friendly-device-name>"
            + "<user-device-name>Sala</user-device-name></device-info>";

        Assert.Equal("Sala", TvDiscovery.ParseRokuName(xml));
    }

    [Fact]
    public void Nome_Roku_cai_para_friendly_e_depois_model_name()
    {
        Assert.Equal("TV da Sala", TvDiscovery.ParseRokuName(
            "<device-info><model-name>7000X</model-name><friendly-device-name>TV da Sala</friendly-device-name></device-info>"));
        Assert.Equal("7000X", TvDiscovery.ParseRokuName("<device-info><model-name>7000X</model-name></device-info>"));
    }

    [Fact]
    public void Nome_Roku_sem_campos_devolve_null()
    {
        Assert.Null(TvDiscovery.ParseRokuName("<device-info></device-info>"));
        Assert.Null(TvDiscovery.ParseRokuName("nao e xml"));
    }
}
