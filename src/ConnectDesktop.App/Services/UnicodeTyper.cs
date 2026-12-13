using System.Runtime.InteropServices;

namespace ConnectDesktop.App.Services;

/// <summary>
/// Digita texto Unicode no PC. No Windows usa SendInput com KEYEVENTF_UNICODE (um evento de tecla
/// para cada char UTF-16). Nos outros sistemas não faz nada. Nunca lança.
/// </summary>
internal static class UnicodeTyper
{
    private const uint InputKeyboard = 1;
    private const uint KeyEventFKeyUp = 0x0002;
    private const uint KeyEventFUnicode = 0x0004;

    public static void Type(string text)
    {
        if (string.IsNullOrEmpty(text) || !OperatingSystem.IsWindows())
            return;

        try
        {
            var inputs = new INPUT[text.Length * 2];
            for (var i = 0; i < text.Length; i++)
            {
                var scan = text[i];
                inputs[i * 2] = KeyInput(scan, 0);
                inputs[i * 2 + 1] = KeyInput(scan, KeyEventFKeyUp);
            }

            var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
            if (sent != inputs.Length)
                Log.Error($"SendInput enviou {sent} de {inputs.Length} eventos de digitação.");
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao digitar texto no PC.", ex);
        }
    }

    private static INPUT KeyInput(char scan, uint flags)
    {
        return new INPUT
        {
            type = InputKeyboard,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = 0,
                    wScan = scan,
                    dwFlags = KeyEventFUnicode | flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }
}
