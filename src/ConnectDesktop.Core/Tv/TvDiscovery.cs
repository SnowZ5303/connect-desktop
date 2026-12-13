// Dono: g02. Descoberta de TVs LG webOS por TCP (3001 e 3000), já que a TV não responde SSDP.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using ConnectDesktop.Core.Net.Internal;

namespace ConnectDesktop.Core.Tv;

/// <summary>
/// Procura TVs LG webOS na rede local testando as portas TCP 3001 (wss) e 3000 (ws) de cada host.
/// Os hosts vêm das sub-redes IPv4 ativas (mesma regra da varredura unicast do DiscoveryService).
/// </summary>
public sealed class TvDiscovery : ITvDiscovery
{
    private static readonly int[] DefaultPorts = { 3001, 3000 };
    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan ScanBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DnsTimeout = TimeSpan.FromMilliseconds(1500);
    private const int MaxParallel = 128;

    private readonly int[] _ports;
    private readonly TimeSpan _connectTimeout;

    public TvDiscovery() : this(DefaultPorts, DefaultConnectTimeout)
    {
    }

    /// <summary>Usado pelos testes: portas e tempo de conexão próprios.</summary>
    internal TvDiscovery(int[] ports, TimeSpan connectTimeout)
    {
        _ports = ports;
        _connectTimeout = connectTimeout;
    }

    /// <summary>
    /// Varre as sub-redes locais e devolve as TVs achadas, ordenadas por IP.
    /// Nunca lança; dura no máximo ~5 s (resultado parcial se o tempo acabar).
    /// </summary>
    public async Task<IReadOnlyList<TvInfo>> ScanAsync(CancellationToken ct = default)
    {
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(ScanBudget);
            var token = budget.Token;

            var candidates = await FindOpenHostsAsync(token);
            var ordered = candidates.OrderBy(SortKey).ToList();

            // Os nomes vêm com tempo limitado (ResolveNameAsync nunca lança e cai em "TV LG (IP)").
            var names = await Task.WhenAll(ordered.Select(ip => ResolveNameAsync(ip, token)));
            return ordered.Select((ip, i) => new TvInfo(ip.ToString(), names[i])).ToList();
        }
        catch (Exception)
        {
            return Array.Empty<TvInfo>();
        }
    }

    /// <summary>Testa um IP (ou nome, resolvido por DNS) digitado. Null se as portas não responderem ou a entrada for inválida.</summary>
    public async Task<TvInfo?> ProbeAsync(string host, CancellationToken ct = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(host))
                return null;

            var ip = await ResolveHostAsync(host.Trim(), ct);
            if (ip == null)
                return null;
            if (!await IsTvAsync(ip, ct))
                return null;

            return new TvInfo(ip.ToString(), await ResolveNameAsync(ip, ct));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Testa todos os hosts em paralelo (até 128). Se o tempo acabar, devolve o que já foi achado.</summary>
    private async Task<List<IPAddress>> FindOpenHostsAsync(CancellationToken token)
    {
        var (networks, own) = LocalIPv4Networks();
        var hosts = SubnetScan.HostsOfAll(networks).Where(h => !own.Contains(h)).ToList();
        var found = new ConcurrentBag<IPAddress>();

        try
        {
            await Parallel.ForEachAsync(
                hosts,
                new ParallelOptions { MaxDegreeOfParallelism = MaxParallel, CancellationToken = token },
                async (ip, t) =>
                {
                    if (await IsTvAsync(ip, t))
                        found.Add(ip);
                });
        }
        catch (OperationCanceledException)
        {
            // Tempo esgotado ou cancelado: segue com o que já foi achado.
        }

        return found.ToList();
    }

    /// <summary>Tenta as portas na ordem; basta uma aberta para ser TV.</summary>
    private async Task<bool> IsTvAsync(IPAddress ip, CancellationToken ct)
    {
        foreach (var port in _ports)
        {
            if (await IsPortOpenAsync(ip, port, ct))
                return true;
        }
        return false;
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

    /// <summary>Nome pela resolução reversa (só a parte antes do primeiro "."); se falhar, "TV LG (IP)".</summary>
    private static async Task<string> ResolveNameAsync(IPAddress ip, CancellationToken ct)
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
            // Sem nome na rede: usa o padrão abaixo.
        }
        return $"TV LG ({ip})";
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
