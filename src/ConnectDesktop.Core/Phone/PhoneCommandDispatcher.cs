using System.Diagnostics;
using System.Text.Json;
using ConnectDesktop.Core.Platform;
using ConnectDesktop.Core.Tv;

namespace ConnectDesktop.Core.Phone;

/// <summary>
/// Executa os comandos JSON que o celular manda em /ws/ctl (ver PhoneContracts.cs).
/// Sem estado. Nunca lança: JSON inválido, comando desconhecido ou campo faltando é ignorado.
/// </summary>
internal sealed class PhoneCommandDispatcher
{
    private const double MoveLimit = 2000;
    private const int MaxTextLength = 500;
    private const int MaxComboKeys = 6;
    private const int MaxDeleteCount = 500;

    private readonly IPhoneActions _actions;

    public PhoneCommandDispatcher(IPhoneActions actions)
    {
        _actions = actions ?? throw new ArgumentNullException(nameof(actions));
    }

    /// <summary>Interpreta um comando (um objeto JSON) e executa a ação correspondente.</summary>
    public void Handle(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            switch (Text(root, "t"))
            {
                case "move": Move(root); break;
                case "abs": Abs(root); break;
                case "btn": Btn(root); break;
                case "click": Click(root); break;
                case "wheel": Wheel(root); break;
                case "key": Key(root); break;
                case "combo": Combo(root); break;
                case "text": TypeTextCmd(root); break;
                case "tvbtn": TvBtn(root); break;
                case "tvmove": TvMove(root); break;
                case "tvclick": TvClick(); break;
                case "tvscroll": TvScroll(root); break;
                case "tvtext": TvText(root); break;
                case "tventer": TvEnter(); break;
                case "tvdel": TvDel(root); break;
                case "tvpower": TvPower(); break;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("PhoneCommandDispatcher: " + ex.GetType().Name + " " + ex.Message);
        }
    }

    // ---- PC ----

    private void Move(JsonElement root)
    {
        if (!Number(root, "dx", out double dx) || !Number(root, "dy", out double dy)) return;
        _actions.MouseMoveRelative(ToInt(dx, -MoveLimit, MoveLimit), ToInt(dy, -MoveLimit, MoveLimit));
    }

    private void Abs(JsonElement root)
    {
        if (!Number(root, "x", out double x) || !Number(root, "y", out double y)) return;
        _actions.MouseMoveNormalized(Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1));
    }

    private void Btn(JsonElement root)
    {
        if (!TryButton(root, out MouseButton button) || !Bool(root, "down", out bool down)) return;
        _actions.MouseButton(button, down);
    }

    private void Click(JsonElement root)
    {
        if (!TryButton(root, out MouseButton button)) return;
        int times = Number(root, "n", out double n) ? ToInt(n, 1, 2) : 1;
        for (int i = 0; i < times; i++)
        {
            _actions.MouseButton(button, true);
            _actions.MouseButton(button, false);
        }
    }

    private void Wheel(JsonElement root)
    {
        if (!Number(root, "dx", out double dx) || !Number(root, "dy", out double dy)) return;
        _actions.MouseWheel(ToInt(dx), ToInt(dy));
    }

    private void Key(JsonElement root)
    {
        if (!Number(root, "hid", out double hid) || !Bool(root, "down", out bool down)) return;
        if (!ToHid(hid, out ushort code)) return;
        _actions.Key(code, down);
    }

    private void Combo(JsonElement root)
    {
        if (!root.TryGetProperty("hids", out JsonElement list) || list.ValueKind != JsonValueKind.Array) return;

        var codes = new List<ushort>();
        foreach (JsonElement item in list.EnumerateArray())
        {
            if (codes.Count >= MaxComboKeys) break;
            if (TryNumber(item, out double value) && ToHid(value, out ushort code)) codes.Add(code);
        }
        if (codes.Count == 0) return;

        foreach (ushort code in codes) _actions.Key(code, true);
        for (int i = codes.Count - 1; i >= 0; i--) _actions.Key(codes[i], false);
    }

    private void TypeTextCmd(JsonElement root)
    {
        string? s = Text(root, "s");
        if (string.IsNullOrEmpty(s)) return;
        _actions.TypeText(Limit(s, MaxTextLength));
    }

    // ---- TV ----

    private void TvBtn(JsonElement root)
    {
        ILgTvClient? tv = _actions.Tv;
        if (tv == null) return;
        if (!Enum.TryParse<TvButton>(Text(root, "name"), true, out TvButton button) || !Enum.IsDefined(button)) return;
        tv.Button(button);
    }

    private void TvMove(JsonElement root)
    {
        ILgTvClient? tv = _actions.Tv;
        if (tv == null || !Number(root, "dx", out double dx) || !Number(root, "dy", out double dy)) return;
        tv.PointerMove(ToInt(dx), ToInt(dy));
    }

    private void TvClick()
    {
        _actions.Tv?.PointerClick();
    }

    private void TvScroll(JsonElement root)
    {
        ILgTvClient? tv = _actions.Tv;
        if (tv == null || !Number(root, "dx", out double dx) || !Number(root, "dy", out double dy)) return;
        tv.PointerScroll(ToInt(dx), ToInt(dy));
    }

    private void TvText(JsonElement root)
    {
        ILgTvClient? tv = _actions.Tv;
        string? s = Text(root, "s");
        if (tv == null || string.IsNullOrEmpty(s)) return;
        Observe(tv.InsertTextAsync(Limit(s, MaxTextLength)));
    }

    private void TvEnter()
    {
        ILgTvClient? tv = _actions.Tv;
        if (tv == null) return;
        Observe(tv.SendEnterAsync());
    }

    private void TvDel(JsonElement root)
    {
        ILgTvClient? tv = _actions.Tv;
        if (tv == null) return;
        int count = Number(root, "n", out double n) ? ToInt(n, 1, MaxDeleteCount) : 1;
        Observe(tv.DeleteCharactersAsync(count));
    }

    private void TvPower()
    {
        ILgTvClient? tv = _actions.Tv;
        if (tv == null) return;
        Observe(tv.TurnOffAsync());
    }

    // ---- auxiliares ----

    /// <summary>Observa a falha de um método async da TV (fire-and-forget), sem deixar exceção sem tratamento.</summary>
    private static void Observe(Task task)
    {
        _ = task.ContinueWith(
            t => Debug.WriteLine("PhoneCommandDispatcher TV: " + t.Exception?.GetBaseException().Message),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    private static bool TryButton(JsonElement root, out MouseButton button)
    {
        switch (Text(root, "b")?.ToLowerInvariant())
        {
            case "left": button = MouseButton.Left; return true;
            case "right": button = MouseButton.Right; return true;
            case "middle": button = MouseButton.Middle; return true;
            default: button = default; return false;
        }
    }

    private static bool ToHid(double value, out ushort code)
    {
        double rounded = Math.Round(value);
        if (rounded < 0 || rounded > ushort.MaxValue)
        {
            code = 0;
            return false;
        }
        code = (ushort)rounded;
        return true;
    }

    /// <summary>Converte para int com arredondamento e limites (padrão: faixa do int).</summary>
    private static int ToInt(double value, double min = int.MinValue, double max = int.MaxValue) =>
        (int)Math.Round(Math.Clamp(value, min, max));

    /// <summary>Corta o texto no limite sem separar um par de surrogates.</summary>
    private static string Limit(string s, int max)
    {
        if (s.Length <= max) return s;
        int cut = max;
        if (char.IsHighSurrogate(s[cut - 1])) cut--;
        return s[..cut];
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Number(JsonElement e, string name, out double value)
    {
        value = 0;
        return e.TryGetProperty(name, out JsonElement v) && TryNumber(v, out value);
    }

    private static bool TryNumber(JsonElement v, out double value)
    {
        value = 0;
        return v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out value);
    }

    private static bool Bool(JsonElement e, string name, out bool value)
    {
        value = false;
        if (!e.TryGetProperty(name, out JsonElement v)) return false;
        if (v.ValueKind == JsonValueKind.True)
        {
            value = true;
            return true;
        }
        return v.ValueKind == JsonValueKind.False;
    }
}
