// Dono: g02. Assinaturas públicas FIXAS.
using System.Text.Json;
using System.Text.Json.Serialization;
using ConnectDesktop.Core.Layout;
using ConnectDesktop.Core.Net;

namespace ConnectDesktop.Core.Settings;

public static class AppPaths
{
    /// <summary>Environment.SpecialFolder.ApplicationData + "ConnectDesktop" (cria a pasta se não existir).</summary>
    public static string DataDir
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ConnectDesktop");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string PairingsFile => Path.Combine(DataDir, "pairings.json");
    public static string LogFile => Path.Combine(DataDir, "connectdesktop.log");
}

/// <summary>Configurações persistidas em JSON (System.Text.Json, enums como texto).</summary>
public sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>Guid "N" gerado na primeira execução.</summary>
    public string DeviceId { get; set; } = "";
    /// <summary>Padrão: Environment.MachineName.</summary>
    public string DeviceName { get; set; } = "";
    public DeviceRole Role { get; set; } = DeviceRole.Secondary;
    /// <summary>Lado em que o PC secundário fica em relação ao principal (configurado no principal).</summary>
    public ScreenSide SecondarySide { get; set; } = ScreenSide.Right;
    /// <summary>Id do último secundário conectado (o principal reconecta sozinho ao vê-lo na rede).</summary>
    public string? LastPeerId { get; set; }
    public bool ShareClipboard { get; set; } = true;
    public bool CheckUpdatesOnStart { get; set; } = true;

    // ---- v1.0.2 (interface nova) ----
    /// <summary>"" = idioma do sistema; senão "pt-BR", "en" ou "es".</summary>
    public string Language { get; set; } = "";
    /// <summary>"System", "Light" ou "Dark".</summary>
    public string ThemeMode { get; set; } = "System";
    /// <summary>Cor de destaque em hexadecimal "#RRGGBB". Padrão azul.</summary>
    public string AccentColor { get; set; } = "#2563EB";
    public bool StartWithSystem { get; set; } = false;
    public bool StartMinimized { get; set; } = false;
    /// <summary>"" = pasta padrão (FileTransferService.DefaultDownloadDir).</summary>
    public string DownloadDir { get; set; } = "";

    // ---- v1.0.5 (TV LG webOS) ----
    /// <summary>IP da TV escolhida ("" = nenhuma).</summary>
    public string TvHost { get; set; } = "";
    public string TvName { get; set; } = "";
    /// <summary>client-key devolvida pela TV no pareamento ("" = ainda não pareada).</summary>
    public string TvClientKey { get; set; } = "";
    /// <summary>Lado da tela em que a TV fica (mouse pela borda). Tem que ser diferente de SecondarySide.</summary>
    public ScreenSide TvSide { get; set; } = ScreenSide.Top;
    /// <summary>Liga o mouse e o teclado do PC na TV pela borda.</summary>
    public bool TvEdgeEnabled { get; set; } = false;
    public string CastPreset { get; set; } = "1080p60";

    // ---- v1.0.7 (várias marcas de TV) ----
    /// <summary>TVs salvas (qualquer marca). Ao carregar, uma TvHost antiga sem entrada aqui vira uma SavedTv LG (migração no TvController).</summary>
    public List<SavedTv> Tvs { get; set; } = new();
    /// <summary>Host da TV ativa (a que o app conecta e controla). "" = nenhuma.</summary>
    public string ActiveTvHost { get; set; } = "";

    // ---- v1.0.6 (celular) ----
    /// <summary>Liga o servidor web do celular ao abrir o app.</summary>
    public bool PhoneEnabled { get; set; } = false;
    public int PhonePort { get; set; } = 8766;
    /// <summary>Qualidade do vídeo do PC no celular (id de CastPreset).</summary>
    public string PhonePreset { get; set; } = "1080p60";
    /// <summary>Celulares autorizados (token só como hash SHA-256 em base64).</summary>
    public List<PhoneDeviceRecord> PhoneDevices { get; set; } = new();

    /// <summary>Carrega de <paramref name="path"/> (padrão AppPaths.SettingsFile). Se não existir/corrompido, cria padrão
    /// (com DeviceId novo e DeviceName = MachineName) e salva. Nunca lança.</summary>
    public static AppSettings Load(string? path = null)
    {
        bool needsSave = false;
        AppSettings? settings = null;
        try
        {
            path ??= AppPaths.SettingsFile;
            if (File.Exists(path))
                settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AppSettings] falha ao ler configurações: {ex.Message}");
            settings = null;
        }

        if (settings == null)
        {
            settings = new AppSettings();
            needsSave = true;
        }

        if (string.IsNullOrWhiteSpace(settings.DeviceId))
        {
            settings.DeviceId = Guid.NewGuid().ToString("N");
            needsSave = true;
        }
        if (string.IsNullOrWhiteSpace(settings.DeviceName))
        {
            settings.DeviceName = Environment.MachineName;
            needsSave = true;
        }

        if (needsSave)
        {
            try
            {
                settings.Save(path);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AppSettings] falha ao salvar configurações: {ex.Message}");
            }
        }

        return settings;
    }

    /// <summary>Grava em arquivo temporário e troca pelo definitivo (escrita atômica).</summary>
    public void Save(string? path = null)
    {
        path ??= AppPaths.SettingsFile;
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tempPath, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* ignora: arquivo temporário órfão */ }
            }
        }
    }

    /// <summary>Ordem dos itens do menu lateral (ids: "connection", "devices", "transfers", "pairs"). Vazia = ordem padrão.</summary>
    public List<string> NavOrder { get; set; } = new();

    /// <param name="version">Versão do app ("1.0.4"), enviada no handshake.</param>
    public DeviceIdentity ToIdentity(string version = "") => new(DeviceId, DeviceName, version);
}

/// <summary>Celular autorizado a usar o visualizador web (v1.0.6).</summary>
public sealed class PhoneDeviceRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>SHA-256 do token, em base64.</summary>
    public string TokenHash { get; set; } = "";
    public DateTime AuthorizedAtUtc { get; set; }
    public DateTime? LastSeenUtc { get; set; }
}

/// <summary>TV salva (v1.0.7).</summary>
public sealed class SavedTv
{
    public string Host { get; set; } = "";
    public string Name { get; set; } = "";
    public ConnectDesktop.Core.Tv.TvBrand Brand { get; set; }
    /// <summary>Credencial da marca (ver ITvClient.ConnectAsync). "" = ainda não pareada.</summary>
    public string Credential { get; set; } = "";
}
