namespace ConnectDesktop.Core.Tv;

/// <summary>
/// O que fazer na TV para uma tecla: um botão do controle remoto, um texto digitado (insertText)
/// ou N apagamentos (deleteCharacters). Só um dos campos é preenchido em cada caso.
/// </summary>
public readonly record struct TvKeyAction(TvButton? Button, string? Text, int Delete);

/// <summary>
/// Converte um código HID de tecla (página 0x07) numa ação da TV.
/// Teclas de atalho viram botões do controle; letras, dígitos, espaço e pontuação US viram texto.
/// Teclas sem correspondência (modificadores, Tab, teclas de função...) retornam null.
/// </summary>
public static class TvKeyMap
{
    public static TvKeyAction? Map(ushort hid, bool shift)
    {
        switch (hid)
        {
            case 0x52: return Button(TvButton.Up);
            case 0x51: return Button(TvButton.Down);
            case 0x50: return Button(TvButton.Left);
            case 0x4F: return Button(TvButton.Right);
            case 0x28: // Enter
            case 0x58: // Enter do teclado numérico
                return Button(TvButton.Enter);
            case 0x29: return Button(TvButton.Back); // Esc
            case 0x4A: return Button(TvButton.Home);
            case 0x2A: return new TvKeyAction(null, null, 1); // Backspace
            case 0x2C: return Text(" ");
        }

        // Letras a..z (A..Z com shift)
        if (hid >= 0x04 && hid <= 0x1D)
        {
            char letter = (char)('a' + (hid - 0x04));
            return Text(shift ? char.ToUpperInvariant(letter).ToString() : letter.ToString());
        }

        // Dígitos 1..9 e 0; com shift, símbolos do layout US
        if (hid >= 0x1E && hid <= 0x27)
        {
            int index = hid - 0x1E;
            if (shift)
                return Text("!@#$%^&*()"[index].ToString());
            return Text(index < 9 ? ((char)('1' + index)).ToString() : "0");
        }

        // Pontuação US básica
        var punctuation = Punctuation(hid, shift);
        if (punctuation is not null)
            return Text(punctuation);

        return null;
    }

    private static TvKeyAction Button(TvButton button) => new(button, null, 0);

    private static TvKeyAction Text(string text) => new(null, text, 0);

    /// <summary>Caractere de pontuação do layout US para o código HID, ou null se não for pontuação suportada.</summary>
    private static string? Punctuation(ushort hid, bool shift) => hid switch
    {
        0x2D => shift ? "_" : "-",   // - _
        0x2E => shift ? "+" : "=",   // = +
        0x2F => shift ? "{" : "[",   // [ {
        0x30 => shift ? "}" : "]",   // ] }
        0x31 => shift ? "|" : "\\",  // \ |
        0x33 => shift ? ":" : ";",   // ; :
        0x34 => shift ? "\"" : "'",  // ' "
        0x36 => shift ? "<" : ",",   // , <
        0x37 => shift ? ">" : ".",   // . >
        0x38 => shift ? "?" : "/",   // / ?
        _ => null
    };
}
