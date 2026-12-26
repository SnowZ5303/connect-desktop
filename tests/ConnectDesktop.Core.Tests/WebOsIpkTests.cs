using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ConnectDesktop.Core.Tv.WebOsApp;
using Xunit;

namespace ConnectDesktop.Core.Tests;

public sealed class WebOsIpkTests
{
    private const string AppTeste = "com.exemplo.teste";
    private const string VersaoTeste = "1.2.3";
    private const int Modo755 = 0x1ED;
    private const int Modo644 = 0x1A4;

    private sealed record Membro(string Nome, byte[] Dados);

    private sealed record Entrada(string Nome, TarEntryType Tipo, UnixFileMode Modo, int Uid, int Gid, byte[] Dados);

    [Fact]
    public void Ar_tem_debian_binary_control_e_data_nesta_ordem()
    {
        byte[] ipk = WebOsIpk.Build(AppTeste, VersaoTeste, ArquivosTeste());

        List<Membro> membros = LerAr(ipk);

        Assert.Equal(new[] { "debian-binary", "control.tar.gz", "data.tar.gz" }, membros.Select(m => m.Nome).ToArray());
        Assert.Equal("2.0\n", Encoding.ASCII.GetString(membros[0].Dados));
    }

    [Fact]
    public void Control_tem_os_campos_do_formato_webos()
    {
        byte[] ipk = WebOsIpk.Build(AppTeste, VersaoTeste, ArquivosTeste());
        byte[] control = LerTarGz(LerAr(ipk)[1].Dados).Single(e => e.Nome == "control").Dados;
        string texto = Encoding.ASCII.GetString(control);

        string[] linhas = texto.Split('\n');
        Assert.Equal("", linhas[^1]);
        Assert.Equal(new[]
        {
            $"Package: {AppTeste}",
            $"Version: {VersaoTeste}",
            "Section: misc",
            "Priority: optional",
            "Architecture: all",
            "Installed-Size: 14",
            "Maintainer: N/A <nobody@example.com>",
            "Description: This is a webOS application.",
            "webOS-Package-Format-Version: 2",
        }, linhas[..9]);
        Assert.StartsWith("webOS-Packager-Version: ", linhas[9], StringComparison.Ordinal);
        Assert.Equal(11, linhas.Length);
        Assert.EndsWith("\n", texto, StringComparison.Ordinal);
    }

    [Fact]
    public void Data_tem_diretorios_antes_dos_arquivos_com_permissoes_e_dono_zero()
    {
        byte[] ipk = WebOsIpk.Build(AppTeste, VersaoTeste, ArquivosTeste());
        List<Entrada> entradas = LerTarGz(LerAr(ipk)[2].Dados);

        string dirApp = "usr/palm/applications/" + AppTeste + "/";
        string dirPacote = "usr/palm/packages/" + AppTeste + "/";
        Assert.Equal(new[]
        {
            "usr/",
            "usr/palm/",
            "usr/palm/applications/",
            dirApp,
            "usr/palm/packages/",
            dirPacote,
            dirApp + "img/",
            dirApp + "index.html",
            dirApp + "img/a.png",
            dirPacote + "packageinfo.json",
        }, entradas.Select(e => e.Nome).ToArray());

        foreach (Entrada e in entradas)
        {
            Assert.Equal(0, e.Uid);
            Assert.Equal(0, e.Gid);
            if (e.Tipo == TarEntryType.Directory)
            {
                Assert.Equal((UnixFileMode)Modo755, e.Modo);
            }
            else
            {
                Assert.Equal(TarEntryType.RegularFile, e.Tipo);
                Assert.Equal((UnixFileMode)Modo644, e.Modo);
            }
        }

        Assert.Equal(TarEntryType.Directory, entradas[0].Tipo);
        Assert.Equal("<html>abc", Encoding.ASCII.GetString(entradas[7].Dados));
    }

    [Fact]
    public void Packageinfo_tem_id_versao_e_app()
    {
        byte[] ipk = WebOsIpk.Build(AppTeste, VersaoTeste, ArquivosTeste());
        Entrada info = LerTarGz(LerAr(ipk)[2].Dados).Single(e => e.Nome.EndsWith("packageinfo.json", StringComparison.Ordinal));

        using JsonDocument doc = JsonDocument.Parse(info.Dados);
        Assert.Equal(AppTeste, doc.RootElement.GetProperty("id").GetString());
        Assert.Equal(VersaoTeste, doc.RootElement.GetProperty("version").GetString());
        Assert.Equal(AppTeste, doc.RootElement.GetProperty("app").GetString());
    }

    [Fact]
    public void Build_e_deterministico()
    {
        byte[] primeiro = WebOsIpk.Build(AppTeste, VersaoTeste, ArquivosTeste());
        byte[] segundo = WebOsIpk.Build(AppTeste, VersaoTeste, ArquivosTeste());

        Assert.Equal(primeiro, segundo);
    }

    [Theory]
    [InlineData("Com.exemplo")]
    [InlineData("com exemplo")]
    [InlineData("com/exemplo")]
    [InlineData("")]
    public void Build_rejeita_appId_invalido(string appId)
    {
        Assert.Throws<ArgumentException>(() => WebOsIpk.Build(appId, VersaoTeste, ArquivosTeste()));
    }

    [Theory]
    [InlineData("1.0")]
    [InlineData("1.0.0.0")]
    [InlineData("v1.0.0")]
    [InlineData("1.0.a")]
    public void Build_rejeita_versao_invalida(string versao)
    {
        Assert.Throws<ArgumentException>(() => WebOsIpk.Build(AppTeste, versao, ArquivosTeste()));
    }

    [Theory]
    [InlineData("../index.html")]
    [InlineData("img/../index.html")]
    [InlineData("/index.html")]
    [InlineData("img\\a.png")]
    [InlineData("img//a.png")]
    [InlineData("")]
    [InlineData("ção.html")]
    public void Build_rejeita_caminho_invalido(string caminho)
    {
        var arquivos = new List<WebOsAppFile> { new(caminho, Encoding.ASCII.GetBytes("x")) };

        Assert.Throws<ArgumentException>(() => WebOsIpk.Build(AppTeste, VersaoTeste, arquivos));
    }

    [Fact]
    public void Build_rejeita_caminho_repetido()
    {
        var arquivos = new List<WebOsAppFile>
        {
            new("index.html", Encoding.ASCII.GetBytes("a")),
            new("index.html", Encoding.ASCII.GetBytes("b")),
        };

        Assert.Throws<ArgumentException>(() => WebOsIpk.Build(AppTeste, VersaoTeste, arquivos));
    }

    [Fact]
    public void Build_rejeita_nome_longo_demais_para_ustar()
    {
        var arquivos = new List<WebOsAppFile> { new(new string('a', 200) + ".png", Encoding.ASCII.GetBytes("x")) };

        Assert.Throws<ArgumentException>(() => WebOsIpk.Build(AppTeste, VersaoTeste, arquivos));
    }

    [Fact]
    public void Build_aceita_nome_longo_dividido_em_prefixo_ustar()
    {
        string caminho = "img/" + new string('x', 80) + ".png";
        var arquivos = new List<WebOsAppFile> { new(caminho, Encoding.ASCII.GetBytes("png")) };

        byte[] ipk = WebOsIpk.Build(AppTeste, VersaoTeste, arquivos);
        List<Entrada> entradas = LerTarGz(LerAr(ipk)[2].Dados);

        Assert.Contains("usr/palm/applications/" + AppTeste + "/" + caminho, entradas.Select(e => e.Nome));
    }

    [Fact]
    public void Appinfo_embutido_tem_id_igual_ao_AppId()
    {
        WebOsAppFile info = WarmupTvApp.Files().Single(f => f.Path == "appinfo.json");

        using JsonDocument doc = JsonDocument.Parse(info.Content);
        Assert.Equal(WarmupTvApp.AppId, doc.RootElement.GetProperty("id").GetString());
        Assert.Equal(WarmupTvApp.Version, doc.RootElement.GetProperty("version").GetString());
        Assert.Equal("index.html", doc.RootElement.GetProperty("main").GetString());
    }

    [Fact]
    public void Index_nao_usa_rede_e_trata_a_tecla_voltar_da_lg()
    {
        WebOsAppFile index = WarmupTvApp.Files().Single(f => f.Path == "index.html");
        string html = Encoding.UTF8.GetString(index.Content);

        Assert.DoesNotContain("http://", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("461", html, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildIpk_do_app_gera_ar_valido_com_o_appId_embutido()
    {
        byte[] ipk = WarmupTvApp.BuildIpk();

        List<Membro> membros = LerAr(ipk);
        Assert.Equal(new[] { "debian-binary", "control.tar.gz", "data.tar.gz" }, membros.Select(m => m.Nome).ToArray());

        List<Entrada> dados = LerTarGz(membros[2].Dados);
        Assert.Contains("usr/palm/applications/" + WarmupTvApp.AppId + "/index.html", dados.Select(e => e.Nome));
        Assert.Contains("usr/palm/packages/" + WarmupTvApp.AppId + "/packageinfo.json", dados.Select(e => e.Nome));
    }

    private static List<WebOsAppFile> ArquivosTeste() => new()
    {
        new("index.html", Encoding.ASCII.GetBytes("<html>abc")),
        new("img/a.png", Encoding.ASCII.GetBytes("12345")),
    };

    private static List<Membro> LerAr(byte[] ipk)
    {
        byte[] magico = Encoding.ASCII.GetBytes("!<arch>\n");
        Assert.True(ipk.AsSpan(0, magico.Length).SequenceEqual(magico));

        var membros = new List<Membro>();
        int pos = magico.Length;
        while (pos < ipk.Length)
        {
            string cabecalho = Encoding.ASCII.GetString(ipk, pos, 60);
            Assert.Equal("`\n", cabecalho.Substring(58, 2));
            string nome = cabecalho.Substring(0, 16).TrimEnd();
            int tamanho = int.Parse(cabecalho.Substring(48, 10).Trim(), CultureInfo.InvariantCulture);
            pos += 60;
            byte[] dados = ipk[pos..(pos + tamanho)];
            membros.Add(new Membro(nome, dados));
            pos += tamanho + (tamanho % 2);
        }
        return membros;
    }

    private static List<Entrada> LerTarGz(byte[] tgz)
    {
        using var gz = new GZipStream(new MemoryStream(tgz), CompressionMode.Decompress);
        using var tar = new MemoryStream();
        gz.CopyTo(tar);
        tar.Position = 0;

        var entradas = new List<Entrada>();
        using var leitor = new TarReader(tar);
        TarEntry? entrada;
        while ((entrada = leitor.GetNextEntry()) is not null)
        {
            byte[] dados = Array.Empty<byte>();
            if (entrada.DataStream is not null)
            {
                using var ms = new MemoryStream();
                entrada.DataStream.CopyTo(ms);
                dados = ms.ToArray();
            }
            entradas.Add(new Entrada(entrada.Name, entrada.EntryType, entrada.Mode, entrada.Uid, entrada.Gid, dados));
        }
        return entradas;
    }
}
