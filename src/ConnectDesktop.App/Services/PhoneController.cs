using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Avalonia.Threading;
using ConnectDesktop.Core.Cast;
using ConnectDesktop.Core.Phone;
using ConnectDesktop.Core.Platform;
using ConnectDesktop.Core.Settings;

namespace ConnectDesktop.App.Services;

/// <summary>
/// Liga a interface ao visualizador web do celular: liga/desliga o servidor, código de pareamento,
/// celulares autorizados e os endereços para abrir no celular.
/// Os eventos são sempre disparados na thread da UI (Dispatcher.UIThread.Post).
/// Nenhum método público lança: erros vão para o Log e para <see cref="ErrorText"/> + <see cref="Changed"/>.
/// </summary>
public sealed class PhoneController
{
    private readonly AppSettings _settings;
    private readonly Action _saveSettings;
    private readonly TvController _tv;
    private readonly PhoneAuth _auth;

    private PhoneActions? _actions;
    private IPhoneServer? _server;
    private string? _errorText;

    public PhoneController(AppSettings settings, Action saveSettings, TvController tv)
    {
        _settings = settings;
        _saveSettings = saveSettings;
        _tv = tv;
        _auth = new PhoneAuth(settings, saveSettings);
        _auth.Changed += RaiseChanged;
    }

    /// <summary>Disparado quando algo muda (ligado, conexões, códigos, celulares). Sempre na thread da UI.</summary>
    public event Action? Changed;

    /// <summary>Autorização por código e lista de celulares.</summary>
    public PhoneAuth Auth => _auth;

    /// <summary>true se o servidor está escutando agora.</summary>
    public bool IsRunning => _server?.IsRunning ?? false;

    /// <summary>Porta em uso (a real, se estiver ligado; senão a porta salva nas configurações).</summary>
    public int Port
    {
        get
        {
            var server = _server;
            return server is { IsRunning: true } ? server.Port : _settings.PhonePort;
        }
    }

    /// <summary>Endereços "http://ip:porta/" dos IPv4 deste PC. O primeiro é o principal (prefere o que tem gateway). Vazio se estiver desligado.</summary>
    public IReadOnlyList<string> Urls
    {
        get
        {
            try
            {
                if (!IsRunning)
                    return Array.Empty<string>();

                var withGateway = new List<string>();
                var others = new List<string>();
                var port = Port;
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up
                        || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback
                        || nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel
                        || IsVirtual(nic))
                        continue;

                    var properties = nic.GetIPProperties();
                    var hasGateway = properties.GatewayAddresses.Any(g =>
                        g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));

                    foreach (var unicast in properties.UnicastAddresses)
                    {
                        var ip = unicast.Address;
                        if (ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip))
                            continue;
                        var bytes = ip.GetAddressBytes();
                        if (bytes[0] == 169 && bytes[1] == 254)
                            continue;

                        var url = $"http://{ip}:{port}/";
                        if (withGateway.Contains(url) || others.Contains(url))
                            continue;
                        (hasGateway ? withGateway : others).Add(url);
                    }
                }
                return withGateway.Concat(others).ToList();
            }
            catch (Exception ex)
            {
                Log.Error("Falha ao listar os endereços deste PC para o celular.", ex);
                return Array.Empty<string>();
            }
        }
    }

    /// <summary>Celulares com a conexão de controle aberta agora.</summary>
    public int ConnectedCount => _server?.ConnectedCount ?? 0;

    /// <summary>Mensagem de erro para a tela (null se não houver).</summary>
    public string? ErrorText => _errorText;

    /// <summary>Chamado pelo AppController.Start, depois de criar a plataforma. Liga o servidor se PhoneEnabled estiver ligado.</summary>
    public void Start(IPlatform platform)
    {
        try
        {
            if (_server is not null)
                return;

            _actions = new PhoneActions(platform, _tv);
            var server = new PhoneServer(_auth, _actions, _ => new FfmpegVideoSource());
            server.Changed += RaiseChanged;
            server.Error += OnServerError;
            _server = server;
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao preparar o servidor do celular.", ex);
            _errorText = Loc.Instance.Format("phone.err.start", ex.Message);
        }

        if (_settings.PhoneEnabled)
            _ = StartServerAsync();
        RaiseChanged();
    }

    /// <summary>Liga ou desliga o servidor e salva PhoneEnabled. Se a porta estiver ocupada, desliga e mostra o erro.</summary>
    public async Task SetEnabledAsync(bool enabled)
    {
        try
        {
            _settings.PhoneEnabled = enabled;
            _saveSettings();

            if (enabled)
            {
                await StartServerAsync();
                return;
            }

            _errorText = null;
            var server = _server;
            if (server is not null)
                await server.StopAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao ligar ou desligar o celular.", ex);
            _errorText = Loc.Instance.Format("phone.err.start", ex.Message);
        }
        RaiseChanged();
    }

    /// <summary>Gera um novo código de 6 dígitos para o pareamento.</summary>
    public void RegenerateCode()
    {
        try
        {
            _auth.RegenerateCode();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao gerar outro código para o celular.", ex);
        }
        RaiseChanged();
    }

    /// <summary>Revoga um celular autorizado.</summary>
    public void Revoke(string id)
    {
        try
        {
            _auth.Revoke(id);
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao revogar o celular.", ex);
        }
        RaiseChanged();
    }

    /// <summary>Fecha o servidor do celular (ao sair do app).</summary>
    public async Task ShutdownAsync()
    {
        var server = _server;
        if (server is null)
            return;

        try
        {
            await server.StopAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao parar o servidor do celular.", ex);
        }

        try
        {
            await server.DisposeAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao encerrar o servidor do celular.", ex);
        }
    }

    private async Task StartServerAsync()
    {
        _errorText = null;
        var server = _server;
        if (server is null)
        {
            Fail(Loc.Instance["phone.err.noPlatform"]);
            RaiseChanged();
            return;
        }

        if (server.IsRunning)
        {
            RaiseChanged();
            return;
        }

        try
        {
            await server.StartAsync(_settings.PhonePort);
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao ligar o servidor do celular.", ex);
            Fail(IsAddressInUse(ex)
                ? Loc.Instance.Format("phone.err.port_busy", _settings.PhonePort)
                : Loc.Instance.Format("phone.err.start", ex.Message));
        }
        RaiseChanged();
    }

    /// <summary>Guarda o erro e desliga o celular nas configurações (para não ligar sozinho com erro).</summary>
    private void Fail(string message)
    {
        _errorText = message;
        if (_settings.PhoneEnabled)
        {
            _settings.PhoneEnabled = false;
            _saveSettings();
        }
    }

    private void OnServerError(string message)
    {
        Log.Error($"Servidor do celular: {message}");
        Dispatcher.UIThread.Post(() =>
        {
            _errorText = message;
            RaiseChanged();
        });
    }

    private static bool IsAddressInUse(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse })
                return true;
        }
        return false;
    }

    /// <summary>Adaptadores virtuais (VPN, Hyper-V, VMware, VirtualBox, WSL): não são a rede do celular.</summary>
    private static bool IsVirtual(NetworkInterface nic)
    {
        var text = $"{nic.Name} {nic.Description}";
        return new[] { "virtual", "vEthernet", "Hyper-V", "VMware", "WSL", "Loopback Pseudo" }
            .Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Dispara Changed na thread da UI.</summary>
    private void RaiseChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
            Changed?.Invoke();
        else
            Dispatcher.UIThread.Post(() => Changed?.Invoke());
    }
}
