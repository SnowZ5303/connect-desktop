namespace ConnectDesktop.Core.Cast;

/// <summary>Procura o executável do FFmpeg usado para transmitir a tela.</summary>
public static class FfmpegLocator
{
    /// <summary>Variável de ambiente com o caminho completo do executável do FFmpeg.</summary>
    public const string EnvVar = "CONNECTDESKTOP_FFMPEG";

    /// <summary>
    /// Retorna o primeiro caminho que existe, nesta ordem: pasta "ffmpeg" ao lado do app,
    /// %LOCALAPPDATA%\ConnectDesktop\ffmpeg, variável CONNECTDESKTOP_FFMPEG e pastas do PATH.
    /// Retorna null se nada for encontrado.
    /// </summary>
    public static string? Find()
    {
        string exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";

        string bundled = Path.Combine(AppContext.BaseDirectory, "ffmpeg", exe);
        if (File.Exists(bundled)) return bundled;

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            string local = Path.Combine(localAppData, "ConnectDesktop", "ffmpeg", exe);
            if (File.Exists(local)) return local;
        }

        string? fromEnv = Environment.GetEnvironmentVariable(EnvVar);
        if (!string.IsNullOrWhiteSpace(fromEnv) && File.Exists(fromEnv)) return fromEnv;

        string? pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathVar)) return null;

        foreach (string dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim().Trim('"'), exe);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException)
            {
                // Pasta inválida no PATH: ignora e segue para a próxima.
            }
        }

        return null;
    }
}
