// Dono: g01. Funções puras do protocolo SSAP da TV LG webOS (montam e leem mensagens, sem rede).
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace ConnectDesktop.Core.Tv;

internal static class LgTvProtocol
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly string[] Permissions =
    {
        "LAUNCH", "LAUNCH_WEBAPP", "APP_TO_APP", "CLOSE", "TEST_OPEN", "TEST_PROTECTED",
        "CONTROL_AUDIO", "CONTROL_DISPLAY", "CONTROL_INPUT_JOYSTICK", "CONTROL_INPUT_MEDIA_RECORDING",
        "CONTROL_INPUT_MEDIA_PLAYBACK", "CONTROL_INPUT_TV", "CONTROL_POWER", "CONTROL_INPUT_TEXT",
        "CONTROL_MOUSE_AND_KEYBOARD", "READ_APP_STATUS", "READ_CURRENT_CHANNEL", "READ_INPUT_DEVICE_LIST",
        "READ_NETWORK_STATE", "READ_RUNNING_APPS", "READ_TV_CHANNEL_LIST", "READ_INSTALLED_APPS",
        "READ_POWER_STATE", "READ_COUNTRY_INFO", "READ_SETTINGS", "WRITE_NOTIFICATION_TOAST",
        "CONTROL_TV_SCREEN", "CAPTURE_TV_SCREEN",
    };

    /// <summary>Mensagem de registro. <paramref name="clientKey"/> null/vazio = omite o campo client-key (pareamento novo).</summary>
    public static string BuildRegister(string? clientKey)
    {
        var payload = new Dictionary<string, object?>
        {
            ["forcePairing"] = false,
            ["pairingType"] = "PROMPT",
            ["manifest"] = new
            {
                manifestVersion = 1,
                appVersion = "1.1",
                permissions = Permissions,
            },
        };
        if (!string.IsNullOrEmpty(clientKey))
            payload["client-key"] = clientKey;

        return JsonSerializer.Serialize(new
        {
            type = "register",
            id = "register_0",
            payload,
        }, JsonOptions);
    }

    /// <summary>Requisição SSAP. Payload null vira objeto vazio.</summary>
    public static string BuildRequest(string id, string uri, object? payload)
    {
        return JsonSerializer.Serialize(new
        {
            type = "request",
            id,
            uri,
            payload = payload ?? new { },
        }, JsonOptions);
    }

    /// <summary>Movimento relativo do ponteiro (dy sem inversão).</summary>
    public static string PointerMove(int dx, int dy)
    {
        return "type:move\n"
            + "dx:" + dx.ToString(CultureInfo.InvariantCulture) + "\n"
            + "dy:" + dy.ToString(CultureInfo.InvariantCulture) + "\n"
            + "down:0\n\n";
    }

    public static string PointerClick() => "type:click\n\n";

    /// <summary>dy positivo = rolar para cima; o soquete da TV usa o sentido oposto, então dy é enviado invertido.</summary>
    public static string PointerScroll(int dx, int dy)
    {
        var invertedDy = -dy;
        return "type:scroll\n"
            + "dx:" + dx.ToString(CultureInfo.InvariantCulture) + "\n"
            + "dy:" + invertedDy.ToString(CultureInfo.InvariantCulture) + "\n\n";
    }

    public static string PointerButton(TvButton button) => "type:button\nname:" + ButtonName(button) + "\n\n";

    /// <summary>Nome enviado no soquete de ponteiro: ToUpperInvariant do enum, exceto D0..D9 que viram "0".."9".</summary>
    public static string ButtonName(TvButton button)
    {
        if (button >= TvButton.D0 && button <= TvButton.D9)
            return ((int)button - (int)TvButton.D0).ToString(CultureInfo.InvariantCulture);
        return button.ToString().ToUpperInvariant();
    }

    /// <summary>Lê payload.launchPoints[] (recebe o objeto payload da resposta de listLaunchPoints).</summary>
    public static List<TvApp> ParseLaunchPoints(JsonElement payload)
    {
        var apps = new List<TvApp>();
        if (payload.ValueKind != JsonValueKind.Object)
            return apps;
        if (!payload.TryGetProperty("launchPoints", out var points) || points.ValueKind != JsonValueKind.Array)
            return apps;

        foreach (var point in points.EnumerateArray())
        {
            if (point.ValueKind != JsonValueKind.Object)
                continue;
            var id = GetString(point, "id");
            if (string.IsNullOrEmpty(id))
                continue;
            apps.Add(new TvApp(id, GetString(point, "title") ?? string.Empty));
        }
        return apps;
    }

    /// <summary>
    /// Ajusta o endereço do soquete de ponteiro. Com conexão segura, usa wss://host:3001 (mesmo host da TV),
    /// no lugar de ws://...:3000 devolvido pela TV. Sem conexão segura, devolve o endereço original.
    /// </summary>
    public static string RewritePointerUrl(string socketPath, bool secure, string host)
    {
        if (!secure || string.IsNullOrWhiteSpace(socketPath))
            return socketPath;
        if (!Uri.TryCreate(socketPath, UriKind.Absolute, out var uri))
            return socketPath;
        return "wss://" + host + ":3001" + uri.PathAndQuery;
    }

    private static string? GetString(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }
}
