using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace ConnectDesktop.Core.Tv.WebOsApp;

/// <summary>
/// Monta o pacote .ipk de um app webOS em memória, no mesmo formato do ares-package:
/// um arquivo ar com "debian-binary", "control.tar.gz" e "data.tar.gz".
/// A saída é determinística (mtime fixo, uid/gid 0, permissões fixas).
/// </summary>
public static class WebOsIpk
{
    /// <summary>Versão do empacotador escrita no campo webOS-Packager-Version do control.</summary>
    private const string PackagerVersion = "1.0.0";

    private const string Maintainer = "N/A <nobody@example.com>";
    private const string RaizApps = "usr/palm/applications/";
    private const string RaizPacotes = "usr/palm/packages/";

    private const UnixFileMode ModoDiretorio = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private const UnixFileMode ModoArquivo = UnixFileMode.UserRead | UnixFileMode.UserWrite
        | UnixFileMode.GroupRead
        | UnixFileMode.OtherRead;

    private static readonly Regex PadraoAppId = new(@"^[a-z0-9.+-]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex PadraoVersao = new(@"^[0-9]+\.[0-9]+\.[0-9]+\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// Gera o .ipk. Lança ArgumentException se o appId, a versão ou algum caminho forem inválidos.
    /// </summary>
    public static byte[] Build(string appId, string version, IReadOnlyList<WebOsAppFile> files)
    {
        ArgumentNullException.ThrowIfNull(appId);
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(files);

        if (!PadraoAppId.IsMatch(appId))
            throw new ArgumentException("appId inválido: use só a-z, 0-9, '.', '+' e '-'.", nameof(appId));
        if (!PadraoVersao.IsMatch(version))
            throw new ArgumentException("version deve estar no formato X.Y.Z (só números).", nameof(version));

        var caminhos = new HashSet<string>(StringComparer.Ordinal);
        long tamanhoInstalado = 0;
        foreach (WebOsAppFile arquivo in files)
        {
            ArgumentNullException.ThrowIfNull(arquivo);
            ValidarCaminho(arquivo.Path);
            if (!caminhos.Add(arquivo.Path))
                throw new ArgumentException($"Caminho repetido no pacote: {arquivo.Path}", nameof(files));
            ArgumentNullException.ThrowIfNull(arquivo.Content);
            tamanhoInstalado += arquivo.Content.Length;
        }

        byte[] controle = MontarControle(appId, version, tamanhoInstalado);
        byte[] dados = MontarDados(appId, version, files);

        using var ar = new MemoryStream();
        ar.Write(Encoding.ASCII.GetBytes("!<arch>\n"));
        EscreverMembroAr(ar, "debian-binary", Encoding.ASCII.GetBytes("2.0\n"));
        EscreverMembroAr(ar, "control.tar.gz", controle);
        EscreverMembroAr(ar, "data.tar.gz", dados);
        return ar.ToArray();
    }

    private static byte[] MontarControle(string appId, string version, long tamanhoInstalado)
    {
        string texto =
            $"Package: {appId}\n" +
            $"Version: {version}\n" +
            "Section: misc\n" +
            "Priority: optional\n" +
            "Architecture: all\n" +
            $"Installed-Size: {tamanhoInstalado.ToString(CultureInfo.InvariantCulture)}\n" +
            $"Maintainer: {Maintainer}\n" +
            "Description: This is a webOS application.\n" +
            "webOS-Package-Format-Version: 2\n" +
            $"webOS-Packager-Version: {PackagerVersion}\n";

        byte[] conteudo = Encoding.ASCII.GetBytes(texto);
        return TarGz(tar => EscreverArquivo(tar, "control", conteudo));
    }

    private static byte[] MontarDados(string appId, string version, IReadOnlyList<WebOsAppFile> files)
    {
        string dirApp = RaizApps + appId;
        string dirPacote = RaizPacotes + appId;

        // Subpastas dos arquivos (ex.: "img" para "img/a.png"), em ordem ordinal: pai sempre antes do filho.
        var subpastas = new SortedSet<string>(StringComparer.Ordinal);
        foreach (WebOsAppFile arquivo in files)
        {
            string pasta = arquivo.Path;
            while (true)
            {
                int barra = pasta.LastIndexOf('/');
                if (barra < 0) break;
                pasta = pasta[..barra];
                subpastas.Add(pasta);
            }
        }

        string infoPacote = $"{{\"id\":\"{appId}\",\"version\":\"{version}\",\"app\":\"{appId}\"}}";

        return TarGz(tar =>
        {
            EscreverDiretorio(tar, "usr");
            EscreverDiretorio(tar, "usr/palm");
            EscreverDiretorio(tar, "usr/palm/applications");
            EscreverDiretorio(tar, dirApp);
            EscreverDiretorio(tar, "usr/palm/packages");
            EscreverDiretorio(tar, dirPacote);
            foreach (string pasta in subpastas)
                EscreverDiretorio(tar, dirApp + "/" + pasta);

            foreach (WebOsAppFile arquivo in files)
                EscreverArquivo(tar, dirApp + "/" + arquivo.Path, arquivo.Content);

            EscreverArquivo(tar, dirPacote + "/packageinfo.json", Encoding.ASCII.GetBytes(infoPacote));
        });
    }

    /// <summary>Tar USTAR em memória, compactado em gzip.</summary>
    private static byte[] TarGz(Action<TarWriter> escrever)
    {
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Ustar, leaveOpen: true))
        {
            escrever(writer);
        }

        using var gz = new MemoryStream();
        using (var gzip = new GZipStream(gz, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gzip.Write(tar.ToArray());
        }
        return gz.ToArray();
    }

    private static void EscreverDiretorio(TarWriter tar, string nome)
    {
        string nomeTar = nome + "/";
        ValidarNomeUstar(nomeTar);
        var entrada = new UstarTarEntry(TarEntryType.Directory, nomeTar)
        {
            Mode = ModoDiretorio,
            Uid = 0,
            Gid = 0,
            UserName = string.Empty,
            GroupName = string.Empty,
            ModificationTime = DateTimeOffset.UnixEpoch,
        };
        tar.WriteEntry(entrada);
    }

    private static void EscreverArquivo(TarWriter tar, string nome, byte[] conteudo)
    {
        ValidarNomeUstar(nome);
        using var dados = new MemoryStream(conteudo, writable: false);
        var entrada = new UstarTarEntry(TarEntryType.RegularFile, nome)
        {
            Mode = ModoArquivo,
            Uid = 0,
            Gid = 0,
            UserName = string.Empty,
            GroupName = string.Empty,
            ModificationTime = DateTimeOffset.UnixEpoch,
            DataStream = dados,
        };
        tar.WriteEntry(entrada);
    }

    /// <summary>Cabeçalho ar de 60 bytes (formato BSD/Debian, sem barra no nome) e conteúdo com preenchimento par.</summary>
    private static void EscreverMembroAr(Stream destino, string nome, byte[] conteudo)
    {
        string cabecalho =
            Campo(nome, 16) +
            Campo("0", 12) +
            Campo("0", 6) +
            Campo("0", 6) +
            Campo("100644", 8) +
            Campo(conteudo.Length.ToString(CultureInfo.InvariantCulture), 10) +
            "`\n";

        destino.Write(Encoding.ASCII.GetBytes(cabecalho));
        destino.Write(conteudo);
        if (conteudo.Length % 2 == 1)
            destino.WriteByte((byte)'\n');
    }

    private static string Campo(string valor, int tamanho)
    {
        if (valor.Length > tamanho)
            throw new ArgumentException($"Campo do ar maior que {tamanho} caracteres: {valor}");
        return valor.PadRight(tamanho);
    }

    /// <summary>Caminho relativo, ASCII, com "/", sem "..", "." ou segmentos vazios.</summary>
    private static void ValidarCaminho(string caminho)
    {
        if (string.IsNullOrEmpty(caminho))
            throw new ArgumentException("Caminho de arquivo vazio.", "files");
        if (caminho[0] == '/' || caminho.Contains('\\'))
            throw new ArgumentException($"Caminho deve ser relativo e usar '/': {caminho}", "files");
        foreach (char c in caminho)
        {
            if (c < 0x20 || c > 0x7E)
                throw new ArgumentException($"Caminho deve ser ASCII: {caminho}", "files");
        }
        foreach (string segmento in caminho.Split('/'))
        {
            if (segmento.Length == 0 || segmento == "." || segmento == "..")
                throw new ArgumentException($"Caminho inválido (segmento vazio, '.' ou '..'): {caminho}", "files");
        }
    }

    /// <summary>O nome precisa caber no USTAR: até 100 bytes, ou dividido em prefixo (até 155) e nome (até 100) por uma barra.</summary>
    private static void ValidarNomeUstar(string nome)
    {
        if (CabeNoUstar(nome)) return;
        throw new ArgumentException($"Caminho longo demais para USTAR: {nome}", "files");
    }

    private static bool CabeNoUstar(string nome)
    {
        if (nome.Length <= 100) return true;
        for (int i = 1; i <= 155 && i < nome.Length - 1; i++)
        {
            if (nome[i] == '/' && nome.Length - i - 1 <= 100)
                return true;
        }
        return false;
    }
}
