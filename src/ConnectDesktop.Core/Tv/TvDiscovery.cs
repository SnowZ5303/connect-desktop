// Dono: g02. Descoberta de TVs por TCP (a TV não responde SSDP). v1.0.7 (g17): várias marcas pelas portas.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Xml.Linq;
using ConnectDesktop.Core.Net.Internal;

namespace ConnectDesktop.Core.Tv;

/// <summary>
/// Procura TVs de todas as marcas na rede local testando portas TCP de cada host:
/// LG webOS (3001/3000), Samsung Tizen (8002/8001), Android TV (6466/6467) e Roku (8060).
/// Os hosts vêm das sub-redes IPv4 ativas (mesma regra da varredura unicast do DiscoveryService).
/// </summary>
public sealed class TvDiscovery : ITvDiscovery
{
    /// <summary>Porta TCP → marca. A marca vem das portas abertas.</summary>
    internal static readonly IReadOnlyDictionary<int, TvBrand> DefaultBrandByPort = new Dictionary<int, TvBrand>
    {
        [3001] = TvBrand.LgWebOs,
        [3000] = TvBrand.LgWebOs,
        [8002] = TvBrand.SamsungTizen,
        [8001] = TvBrand.SamsungTizen,
        [6466] = TvBrand.AndroidTv,
        [6467] = TvBrand.AndroidTv,
        [8060] = TvBrand.Roku,
    };

    /// <summary>Ordem de preferência quando um host tem portas de várias marcas.</summary>
    private static readonly TvBrand[] BrandPreference = { TvBrand.LgWebOs, TvBrand.SamsungTizen, TvBrand.Roku, TvBrand.AndroidTv };

    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan ScanBudget = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan DnsTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan NameTimeout = TimeSpan.FromMilliseconds(1500);
    private const int MaxParallel = 128;

    // Usado só para os GET de nome (Samsung e Roku); cada chamada tem seu próprio tempo limite.
    private static readonly HttpClient NameHttp = new() { Timeout = TimeSpan.FromSeconds(3) };

    private readonly IReadOnlyDictionary<int, TvBrand> _brandByPort;
    private readonly TimeSpan _connectTimeout;

    public TvDiscovery() : this(DefaultBrandByPort, DefaultConnectTimeout)
    {
    }

    /// <summary>Usado pelos testes: portas (e marca de cada uma) e tempo de conexão próprios.</summary>
    internal TvDiscovery(IReadOnlyDictionary<int, TvBrand> brandByPort, TimeSpan connectTimeout)
    {
        _brandByPort = brandByPort;
        _connectTimeout = connectTimeout;
    }

    /// <summary>
    /// Varre as sub-redes locais e devolve as TVs achadas, ordenadas por IP.
    /// Nunca lança; dura no máximo ~6 s (resultado parcial se o tempo acabar).
    /// </summary>
    public async Task<IReadOnlyList<TvInfo>> ScanAsync(CancellationToken ct = default)
    {
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(ScanBudget);
            var token = budget.Token;

            var found = await FindTvsAsync(token);
            return found.OrderBy(tv => SortKey(IPAddress.Parse(tv.Host))).ToList();
        }
        catch (Exception)
        {
            return Array.Empty<TvInfo>();
        }
    }

    /// <summary>Testa um IP (ou nome, resolvido por DNS) digitado. Null se nenhuma porta conhecida responder ou a entrada for inválida.</summary>
    public async Task<TvInfo?> ProbeAsync(string host, CancellationToken ct = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(host))
                return null;

            var ip = await ResolveHostAsync(host.Trim(), ct);
            if (ip == null)
                return null;

            return await ProbeHostAsync(ip, ct);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Testa todos os hosts em paralelo (até 128). Se o tempo acabar, devolve o que já foi achado.</summary>
    private async Task<List<TvInfo>> FindTvsAsync(CancellationToken token)
    {
        var (networks, own) = LocalIPv4Networks();
        var hosts = SubnetScan.HostsOfAll(networks).Where(h => !own.Contains(h)).ToList();
        var found = new ConcurrentBag<TvInfo>();

        try
        {
            await Parallel.ForEachAsync(
                hosts,
                new ParallelOptions { MaxDegreeOfParallelism = MaxParallel, CancellationToken = token },
                async (ip, t) =>
                {
                    var tv = await ProbeHostAsync(ip, t);
                    if (tv != null)
                        found.Add(tv);
                });
        }
        catch (OperationCanceledException)
        {
            // Tempo esgotado ou cancelado: segue com o que já foi achado.
        }

        return found.ToList();
    }

    /// <summary>
    /// Testa as portas do host e decide a marca. Samsung só vale se o GET de confirmação responder com JSON da Samsung;
    /// se não confirmar, a marca cai para a próxima da preferência entre as portas restantes.
    /// </summary>
    private async Task<TvInfo?> ProbeHostAsync(IPAddress ip, CancellationToken ct)
    {
        var open = await OpenPortsAsync(ip, ct);
        var brand = DecideBrand(open, _brandByPort);
        string? deviceName = null;

        if (brand == TvBrand.SamsungTizen)
        {
            var samsung = await FetchSamsungInfoAsync(ip, ct);
            if (samsung.Confirmed)
            {
                deviceName = samsung.Name;
            }
            else
            {
                brand = DecideBrand(open.Where(p => _brandByPort[p] != TvBrand.SamsungTizen), _brandByPort);
            }
        }

        if (brand == null)
            return null;

        if (brand == TvBrand.Roku)
            deviceName = await FetchRokuNameAsync(ip, ct);

        // Nome: o da própria TV; senão a resolução reversa; senão "TV <Marca> (IP)".
        string finalName;
        if (!string.IsNullOrWhiteSpace(deviceName))
            finalName = deviceName.Trim();
        else
            finalName = await ReverseDnsShortNameAsync(ip, ct) ?? DefaultName(brand.Value, ip);
        return new TvInfo(ip.ToString(), finalName, brand.Value);
    }

    /// <summary>Quais das portas conhecidas estão abertas neste host (todas testadas em paralelo).</summary>
    private async Task<HashSet<int>> OpenPortsAsync(IPAddress ip, CancellationToken ct)
    {
        var ports = _brandByPort.Keys.ToList();
        var results = await Task.WhenAll(ports.Select(async port => await IsPortOpenAsync(ip, port, ct)));
        return ports.Where((_, i) => results[i]).ToHashSet();
    }

    /// <summary>Marca de maior preferência entre as portas abertas (LG, Samsung, Roku, Android TV). Null se nenhuma.</summary>
    internal static TvBrand? DecideBrand(IEnumerable<int> openPorts, IReadOnlyDictionary<int, TvBrand> brandByPort)
    {
        var brands = openPorts.Where(brandByPort.ContainsKey).Select(p => brandByPort[p]).ToHashSet();
        foreach (var brand in BrandPreference)
        {
            if (brands.Contains(brand))
                return brand;
        }
        return null;
    }

    /// <summary>Conexão TCP com tempo curto. Qualquer erro (recusada, tempo esgotado, cancelamento) vira "fechada".</summary>
    private async Task<bool> IsPortOpenAsync(IPAddress ip, int port, CancellationToken ct)
    {
        try
        {
            using var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_connectTimeout);
            await socket.ConnectAsync(ip, port, timeout.Token);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>IP literal vai direto; nome é resolvido por DNS (preferindo IPv4).</summary>
    private static async Task<IPAddress?> ResolveHostAsync(string text, CancellationToken ct)
    {
        if (IPAddress.TryParse(text, out var literal))
            return literal;

        var addresses = await Dns.GetHostAddressesAsync(text).WaitAsync(DnsTimeout, ct);
        return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault();
    }

    /// <summary>Primeira parte do nome pela resolução reversa; null se falhar.</summary>
    private static async Task<string?> ReverseDnsShortNameAsync(IPAddress ip, CancellationToken ct)
    {
        try
        {
            var entry = await Dns.GetHostEntryAsync(ip).WaitAsync(DnsTimeout, ct);
            var shortName = entry.HostName.Split('.')[0];
            if (shortName.Length > 0)
                return shortName;
        }
        catch (Exception)
        {
            // Sem nome na rede: quem chama usa o padrão.
        }
        return null;
    }

    /// <summary>Nome padrão da marca quando a TV e a rede não dão nome.</summary>
    private static string DefaultName(TvBrand brand, IPAddress ip) => brand switch
    {
        TvBrand.LgWebOs => $"TV LG ({ip})",
        TvBrand.SamsungTizen => $"TV Samsung ({ip})",
        TvBrand.AndroidTv => $"Android TV ({ip})",
        TvBrand.Roku => $"Roku ({ip})",
        _ => $"TV ({ip})",
    };

    /// <summary>GET http://IP:8001/api/v2/ → (confirmou se é Samsung, device.name).</summary>
    private static async Task<(bool Confirmed, string? Name)> FetchSamsungInfoAsync(IPAddress ip, CancellationToken ct)
    {
        try
        {
            var json = await GetStringWithTimeoutAsync($"http://{ip}:8001/api/v2/", ct);
            if (json == null)
                return (false, null);
            return ParseSamsungInfo(json);
        }
        catch (Exception)
        {
            return (false, null);
        }
    }

    /// <summary>GET http://IP:8060/query/device-info → nome da Roku, ou null.</summary>
    private static async Task<string?> FetchRokuNameAsync(IPAddress ip, CancellationToken ct)
    {
        try
        {
            var xml = await GetStringWithTimeoutAsync($"http://{ip}:8060/query/device-info", ct);
            return xml == null ? null : ParseRokuName(xml);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>GET com tempo limite próprio. Devolve null se o código não for de sucesso.</summary>
    private static async Task<string?> GetStringWithTimeoutAsync(string url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(NameTimeout);
        using var response = await NameHttp.GetAsync(url, timeout.Token);
        if (!response.IsSuccessStatusCode)
            return null;
        return await response.Content.ReadAsStringAsync(timeout.Token);
    }

    /// <summary>
    /// Lê o JSON de GET /api/v2/ da Samsung: confirma pelo "type":"Samsung SmartTV" e devolve device.name.
    /// </summary>
    internal static (bool Confirmed, string? Name) ParseSamsungInfo(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (false, null);
            if (!root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "Samsung SmartTV")
                return (false, null);
            if (!root.TryGetProperty("device", out var device) || device.ValueKind != JsonValueKind.Object)
                return (true, null);
            if (!device.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
                return (true, null);
            return (true, name.GetString());
        }
        catch (Exception)
        {
            return (false, null);
        }
    }

    /// <summary>Nome da Roku pelo XML de /query/device-info: user-device-name, senão friendly-device-name, senão model-name.</summary>
    internal static string? ParseRokuName(string xml)
    {
        try
        {
            var root = XDocument.Parse(xml).Root;
            if (root == null)
                return null;
            foreach (var element in new[] { "user-device-name", "friendly-device-name", "model-name" })
            {
                var value = root.Element(element)?.Value.Trim();
                if (!string.IsNullOrEmpty(value))
                    return value;
            }
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// (IP, máscara) das interfaces IPv4 ativas (não loopback; com gateway ou rede privada) e o conjunto dos próprios IPs.
    /// Uma NIC problemática não derruba as demais.
    /// </summary>
    private static (List<(IPAddress Address, IPAddress? Mask)> Networks, HashSet<IPAddress> Own) LocalIPv4Networks()
    {
        var networks = new List<(IPAddress Address, IPAddress? Mask)>();
        var own = new HashSet<IPAddress>();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                var props = nic.GetIPProperties();
                var hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork);
                foreach (var unicast in props.UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address))
                        continue;

                    own.Add(address);
                    if (!hasGateway && !SubnetScan.IsPrivate(address))
                        continue;
                    networks.Add((address, unicast.IPv4Mask));
                }
            }
            catch (Exception)
            {
                // NIC problemática (ex.: VPN /32): ignora e segue.
            }
        }

        return (networks, own);
    }

    /// <summary>Chave numérica para ordenar IPv4 por endereço.</summary>
    private static uint SortKey(IPAddress ip) => BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());
}
