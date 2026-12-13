// Dono: g15. Códigos de tecla Android (KeyEvent.KEYCODE_*) usados no remote_key_inject, e o mapa dos botões de TvButton.
using ConnectDesktop.Core.Tv;

namespace ConnectDesktop.Core.Tv.AndroidTv;

/// <summary>Teclas Android enviadas pelo controle remoto (remote_key_inject) e direções do envio.</summary>
public static class AndroidTvKeys
{
    /// <summary>Direção do envio: pressionar (início de toque longo).</summary>
    public const int DirectionStartLong = 1;
    /// <summary>Direção do envio: soltar (fim de toque longo).</summary>
    public const int DirectionEndLong = 2;
    /// <summary>Direção do envio: toque curto (pressiona e solta).</summary>
    public const int DirectionShort = 3;

    public const int KeyDpadCenter = 23;
    public const int KeyEnter = 66;
    public const int KeyDel = 67;
    public const int KeySpace = 62;
    public const int KeyShiftLeft = 59;
    public const int KeyLetterA = 29;
    public const int KeyDigit0 = 7;
    public const int KeyPower = 26;

    private static readonly Dictionary<TvButton, int> ButtonCodes = new()
    {
        [TvButton.Up] = 19,
        [TvButton.Down] = 20,
        [TvButton.Left] = 21,
        [TvButton.Right] = 22,
        [TvButton.Enter] = 23,
        [TvButton.Back] = 4,
        [TvButton.Home] = 3,
        [TvButton.Exit] = 4,
        [TvButton.Menu] = 82,
        [TvButton.Info] = 165,
        [TvButton.VolumeUp] = 24,
        [TvButton.VolumeDown] = 25,
        [TvButton.Mute] = 164,
        [TvButton.ChannelUp] = 166,
        [TvButton.ChannelDown] = 167,
        [TvButton.Play] = 126,
        [TvButton.Pause] = 127,
        [TvButton.Stop] = 86,
        [TvButton.Rewind] = 89,
        [TvButton.FastForward] = 90,
        [TvButton.Red] = 183,
        [TvButton.Green] = 184,
        [TvButton.Yellow] = 185,
        [TvButton.Blue] = 186,
        [TvButton.D0] = 7,
        [TvButton.D1] = 8,
        [TvButton.D2] = 9,
        [TvButton.D3] = 10,
        [TvButton.D4] = 11,
        [TvButton.D5] = 12,
        [TvButton.D6] = 13,
        [TvButton.D7] = 14,
        [TvButton.D8] = 15,
        [TvButton.D9] = 16,
    };

    /// <summary>Código Android do botão, ou null se o botão não tiver tecla correspondente.</summary>
    public static int? KeyCodeOf(TvButton button) => ButtonCodes.TryGetValue(button, out var code) ? code : null;

    /// <summary>
    /// Converte um caractere ASCII (letra, dígito ou espaço) em tecla. Maiúscula vem com <paramref name="shift"/> = true
    /// (o chamador envia SHIFT_LEFT antes). Outros caracteres retornam false.
    /// </summary>
    public static bool TryKeyCodeForChar(char c, out int keyCode, out bool shift)
    {
        shift = false;
        keyCode = 0;
        if (c >= 'a' && c <= 'z')
        {
            keyCode = KeyLetterA + (c - 'a');
            return true;
        }
        if (c >= 'A' && c <= 'Z')
        {
            keyCode = KeyLetterA + (c - 'A');
            shift = true;
            return true;
        }
        if (c >= '0' && c <= '9')
        {
            keyCode = KeyDigit0 + (c - '0');
            return true;
        }
        if (c == ' ')
        {
            keyCode = KeySpace;
            return true;
        }
        return false;
    }
}
