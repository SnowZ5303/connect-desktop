// Dono: g14. Funções puras do protocolo samsung.remote.control da TV Samsung Tizen (montam e leem mensagens, sem rede).
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace ConnectDesktop.Core.Tv.Samsung;

internal static class SamsungProtocol
{
    /// <summary>Nome do app mostrado na TV (codificado em base64 na URL de conexão).</summary>
    public const string AppName = "Connect Desktop";
    public const string ChannelPath = "/api/v2/channels/samsung.remote.control";
    public const string BrowserAppId = "org.tizen.browser";
    public const string KeyUp = "KEY_UP";
    public const string KeyDown = "KEY_DOWN";
    public const string KeyPower = "KEY_POWER";
    public const string KeyBackspace = "KEY_BACKSPACE";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>URI do canal de controle. <paramref name="token"/> null/vazio = omite o parâmetro token.</summary>
    public static Uri ChannelUri(string scheme, string host, int port, string? token)
    {
        var name = Convert.ToBase64String(Encoding.UTF8.GetBytes(AppName));
        var query = "name=" + Uri.EscapeDataString(name);
        if (!string.IsNullOrEmpty(token))
            query += "&token=" + Uri.EscapeDataString(token);
        return new Uri($"{scheme}://{host}:{port}{ChannelPath}?{query}");
    }

    /// <summary>Nome SendRemoteKey do botão (mapa completo de <see cref="TvButton"/>).</summary>
    public static string KeyFor(TvButton button) => button switch
    {
        TvButton.Up => "KEY_UP",
        TvButton.Down => "KEY_DOWN",
        TvButton.Left => "KEY_LEFT",
        TvButton.Right => "KEY_RIGHT",
        TvButton.Enter => "KEY_ENTER",
        TvButton.Back => "KEY_RETURN",
        TvButton.Home => "KEY_HOME",
        TvButton.Exit => "KEY_EXIT",
        TvButton.Menu => "KEY_MENU",
        TvButton.Info => "KEY_INFO",
        TvButton.VolumeUp => "KEY_VOLUP",
        TvButton.VolumeDown => "KEY_VOLDOWN",
        TvButton.Mute => "KEY_MUTE",
        TvButton.ChannelUp => "KEY_CHUP",
        TvButton.ChannelDown => "KEY_CHDOWN",
        TvButton.Play => "KEY_PLAY",
        TvButton.Pause => "KEY_PAUSE",
        TvButton.Stop => "KEY_STOP",
        TvButton.Rewind => "KEY_REWIND",
        TvButton.FastForward => "KEY_FF",
        TvButton.Red => "KEY_RED",
        TvButton.Green => "KEY_GREEN",
        TvButton.Yellow => "KEY_YELLOW",
        TvButton.Blue => "KEY_CYAN",
        TvButton.D0 => "KEY_0",
        TvButton.D1 => "KEY_1",
        TvButton.D2 => "KEY_2",
        TvButton.D3 => "KEY_3",
        TvButton.D4 => "KEY_4",
        TvButton.D5 => "KEY_5",
        TvButton.D6 => "KEY_6",
        TvButton.D7 => "KEY_7",
        TvButton.D8 => "KEY_8",
        TvButton.D9 => "KEY_9",
        _ => throw new ArgumentOutOfRangeException(nameof(button), button, "Botão sem tecla Samsung."),
    };

    /// <summary>Tecla pelo nome KEY_ (SendRemoteKey, Click).</summary>
    public static string BuildKey(string key)
    {
        return Remote(new
        {
            Cmd = "Click",
            DataOfCmd = key,
            Option = "false",
            TypeOfRemote = "SendRemoteKey",
        });
    }

    /// <summary>Movimento relativo do ponteiro. <paramref name="timeMs"/> = ms desde epoch.</summary>
    public static string BuildMove(int dx, int dy, long timeMs)
    {
        return Remote(new
        {
            Cmd = "Move",
            Position = new { x = dx, y = dy, Time = timeMs.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            TypeOfRemote = "ProcessMouseDevice",
        });
    }

    /// <summary>Clique esquerdo do ponteiro.</summary>
    public static string BuildClick()
    {
        return Remote(new
        {
            Cmd = "LeftClick",
            TypeOfRemote = "ProcessMouseDevice",
        });
    }

    /// <summary>Texto em base64 UTF-8 (só funciona com teclado aberto na TV).</summary>
    public static string BuildText(string text)
    {
        return Remote(new
        {
            Cmd = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
            DataOfCmd = "base64",
            TypeOfRemote = "SendInputString",
        });
    }

    /// <summary>Envia Enter ao campo de texto aberto.</summary>
    public static string BuildEnter()
    {
        return Remote(new
        {
            Cmd = "",
            TypeOfRemote = "SendInputEnd",
        });
    }

    /// <summary>Pede a lista de apps instalados (a resposta vem no evento ed.installedApp.get).</summary>
    public static string BuildListApps()
    {
        return Emit(new
        {
            @event = "ed.installedApp.get",
            to = "host",
        });
    }

    /// <summary>Abre um app pelo id. Ids com "." usam NATIVE_LAUNCH; os demais, DEEP_LINK.</summary>
    public static string BuildLaunchApp(string appId)
    {
        return Emit(new
        {
            @event = "ed.apps.launch",
            to = "host",
            data = new
            {
                appId,
                action_type = appId.Contains('.') ? "NATIVE_LAUNCH" : "DEEP_LINK",
            },
        });
    }

    /// <summary>Abre um link no navegador da TV (metaTag = url).</summary>
    public static string BuildOpenUrl(string url)
    {
        return Emit(new
        {
            @event = "ed.apps.launch",
            to = "host",
            data = new
            {
                appId = BrowserAppId,
                action_type = "NATIVE_LAUNCH",
                metaTag = url,
            },
        });
    }

    /// <summary>Token do evento ms.channel.connect (null se não vier ou vier vazio).</summary>
    public static string? ParseToken(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("token", out var token)
            || token.ValueKind != JsonValueKind.String)
            return null;
        var value = token.GetString();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    /// <summary>Apps do evento ed.installedApp.get (data.data[] com appId e name). Itens sem appId são ignorados.</summary>
    public static List<TvApp> ParseInstalledApps(JsonElement root)
    {
        var apps = new List<TvApp>();
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("data", out var list)
            || list.ValueKind != JsonValueKind.Array)
            return apps;

        foreach (var item in list.EnumerateArray())
        {
            var appId = GetString(item, "appId");
            if (string.IsNullOrEmpty(appId))
                continue;
            apps.Add(new TvApp(appId, GetString(item, "name") ?? appId));
        }
        return apps;
    }

    public static string? GetString(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }

    private static string Remote(object parameters)
    {
        return JsonSerializer.Serialize(new
        {
            method = "ms.remote.control",
            @params = parameters,
        }, JsonOptions);
    }

    private static string Emit(object parameters)
    {
        return JsonSerializer.Serialize(new
        {
            method = "ms.channel.emit",
            @params = parameters,
        }, JsonOptions);
    }
}
