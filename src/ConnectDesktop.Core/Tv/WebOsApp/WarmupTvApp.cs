using System.Reflection;
using System.Text.Json;

namespace ConnectDesktop.Core.Tv.WebOsApp;

/// <summary>
/// App "Aquecer a TV" para a TV LG webOS. Os arquivos vêm embutidos da pasta app/ (recursos "webosapp/&lt;arquivo&gt;")
/// e o .ipk é montado em memória na hora de instalar.
/// </summary>
public static class WarmupTvApp
{
    /// <summary>Id do app; é o mesmo "id" do appinfo.json.</summary>
    public const string AppId = "com.connectdesktop.aquecertv";

    private const string PrefixoRecurso = "webosapp/";
    private const string RecursoInfo = "webosapp/appinfo.json";

    private static readonly Lazy<string> VersaoLazy = new(LerVersao);

    /// <summary>Versão do app, lida do appinfo.json embutido.</summary>
    public static string Version => VersaoLazy.Value;

    /// <summary>Arquivos do app embutidos, em ordem de nome (ordinal), para a saída ser sempre igual.</summary>
    public static IReadOnlyList<WebOsAppFile> Files()
    {
        Assembly assembly = typeof(WarmupTvApp).Assembly;
        var nomes = assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(PrefixoRecurso, StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        var arquivos = new List<WebOsAppFile>(nomes.Count);
        foreach (string nome in nomes)
        {
            arquivos.Add(new WebOsAppFile(nome[PrefixoRecurso.Length..], LerRecurso(assembly, nome)));
        }

        if (arquivos.Count == 0)
            throw new InvalidOperationException("Os arquivos do app \"Aquecer a TV\" não estão embutidos.");
        return arquivos;
    }

    /// <summary>Pacote .ipk do app, montado em memória.</summary>
    public static byte[] BuildIpk() => WebOsIpk.Build(AppId, Version, Files());

    private static string LerVersao()
    {
        byte[] info = LerRecurso(typeof(WarmupTvApp).Assembly, RecursoInfo);
        using JsonDocument doc = JsonDocument.Parse(info);
        string? versao = doc.RootElement.GetProperty("version").GetString();
        if (string.IsNullOrEmpty(versao))
            throw new InvalidOperationException("appinfo.json do app \"Aquecer a TV\" sem versão.");
        return versao;
    }

    private static byte[] LerRecurso(Assembly assembly, string nome)
    {
        using Stream stream = assembly.GetManifestResourceStream(nome)
            ?? throw new InvalidOperationException($"Recurso embutido não encontrado: {nome}");
        using var memoria = new MemoryStream();
        stream.CopyTo(memoria);
        return memoria.ToArray();
    }
}
