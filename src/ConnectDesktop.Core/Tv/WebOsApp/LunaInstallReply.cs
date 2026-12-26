using System.Text;
using System.Text.Json;

namespace ConnectDesktop.Core.Tv.WebOsApp;

/// <summary>Resultado decidido da instalação lida do luna-send-pub.</summary>
internal sealed record LunaInstallResult(bool Success, string Message);

/// <summary>
/// Acumula o texto que chega do luna-send-pub e devolve o resultado assim que um objeto JSON
/// completo decidir a instalação. Um objeto pode vir partido em vários pedaços, e um pedaço
/// pode trazer vários objetos.
/// </summary>
internal sealed class LunaInstallReply
{
    private readonly StringBuilder _objeto = new();
    private int _profundidade;
    private bool _emTexto;
    private bool _escape;
    private LunaInstallResult? _resultado;

    /// <summary>Recebe mais texto. Devolve o resultado quando houver, senão null (a instalação continua).</summary>
    public LunaInstallResult? Feed(string text)
    {
        if (_resultado is not null)
            return _resultado;

        foreach (var c in text)
        {
            if (_profundidade == 0 && c != '{')
                continue; // texto fora de JSON (ex.: linhas soltas) é descartado

            _objeto.Append(c);

            if (_emTexto)
            {
                if (_escape) _escape = false;
                else if (c == '\\') _escape = true;
                else if (c == '"') _emTexto = false;
                continue;
            }

            switch (c)
            {
                case '"':
                    _emTexto = true;
                    break;
                case '{':
                    _profundidade++;
                    break;
                case '}':
                    _profundidade--;
                    if (_profundidade == 0)
                    {
                        var json = _objeto.ToString();
                        _objeto.Clear();
                        var decidido = Avaliar(json);
                        if (decidido is not null)
                        {
                            _resultado = decidido;
                            return _resultado;
                        }
                    }
                    break;
            }
        }

        return null;
    }

    /// <summary>Lê um objeto completo e decide, ou devolve null se ele ainda não decide nada.</summary>
    private static LunaInstallResult? Avaliar(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null; // objeto inválido: ignora e segue lendo
        }

        using (doc)
        {
            var raiz = doc.RootElement;
            if (raiz.ValueKind != JsonValueKind.Object)
                return null;

            if (raiz.TryGetProperty("returnValue", out var retorno) && retorno.ValueKind == JsonValueKind.False)
            {
                var erro = TextoDe(raiz, "errorText") ?? TextoDe(raiz, "errorMessage") ?? "A TV recusou o pacote.";
                return new LunaInstallResult(false, erro);
            }

            if (!raiz.TryGetProperty("details", out var detalhes) || detalhes.ValueKind != JsonValueKind.Object)
                return null;

            var estado = TextoDe(detalhes, "state");
            if (estado is null)
                return null;

            if (estado.Contains("failed", StringComparison.OrdinalIgnoreCase))
                return new LunaInstallResult(false, TextoDe(detalhes, "reason") ?? estado);

            if (string.Equals(estado, "installed", StringComparison.Ordinal) ||
                estado.StartsWith("SUCCESS", StringComparison.Ordinal))
                return new LunaInstallResult(true, "Instalado.");

            return null; // outro estado: continua
        }
    }

    private static string? TextoDe(JsonElement elemento, string nome) =>
        elemento.TryGetProperty(nome, out var valor) && valor.ValueKind == JsonValueKind.String
            ? valor.GetString()
            : null;
}
