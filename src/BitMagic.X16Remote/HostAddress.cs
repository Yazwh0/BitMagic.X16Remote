using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace BitMagic.X16Remote;

/// <summary>
/// Works out what the X16 should dial to reach this PC: its name, if the network's DNS knows it
/// (so the SD card keeps working when the PC's address changes), with its current IPv4 address
/// as the fallback.
/// </summary>
public static class HostAddress
{
    /// <param name="Name">A name the network's DNS resolves to this PC, or null.</param>
    /// <param name="Address">This PC's IPv4 address on the network with the default route.</param>
    /// <param name="Reason">What was checked, to show the user.</param>
    public sealed record Choice(string? Name, string Address, string Reason)
    {
        /// <summary>What to dial first.</summary>
        public string Primary => Name ?? Address;
        /// <summary>What to dial if that fails, or null if there's only the one.</summary>
        public string? Fallback => Name != null ? Address : null;
    }

    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The PC can't ask the WiFi card what it would resolve, and Windows always resolves its own
    /// name locally, so this asks the DNS server DHCP gave this PC (which the card gets too) for the
    /// bare name and the name with the DHCP domain. One query to one server per name.
    /// </summary>
    public static async Task<Choice> ChooseAsync(CancellationToken cancellationToken = default)
    {
        var network = PrimaryNetwork() ?? throw new InvalidOperationException("This PC doesn't seem to be on a network (no adapter with a default route and an IPv4 address).");
        var hostName = Dns.GetHostName();
        var candidates = new List<string> { hostName };
        if (!string.IsNullOrEmpty(network.Suffix))
            candidates.Add($"{hostName}.{network.Suffix}");

        if (network.DnsServers.Count == 0)
            return new Choice(null, network.Address.ToString(), $"No DNS server on this network to check {hostName} with, so the X16 dials {network.Address}.");

        foreach (var name in candidates)
        {
            foreach (var server in network.DnsServers)
            {
                var addresses = await QueryAsync(server, name, cancellationToken);
                if (addresses.Contains(network.Address))
                    return new Choice(name, network.Address.ToString(), $"The network's DNS ({server}) knows {name}, so the X16 dials that, then {network.Address} if it can't.");
            }
        }
        return new Choice(null, network.Address.ToString(),
            $"The network's DNS doesn't know {string.Join(" or ", candidates)} as {network.Address}, so the X16 dials the address. If it changes, write the files again.");
    }

    private sealed record Network(IPAddress Address, IReadOnlyList<IPAddress> DnsServers, string Suffix);

    private static Network? PrimaryNetwork()
    {
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            var properties = adapter.GetIPProperties();
            if (!properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
                continue;
            var address = properties.UnicastAddresses.FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork)?.Address;
            if (address == null)
                continue;
            var dns = properties.DnsAddresses.Where(d => d.AddressFamily == AddressFamily.InterNetwork).ToList();
            return new Network(address, dns, properties.DnsSuffix ?? "");
        }
        return null;
    }

    /// <summary>A DNS query for <paramref name="name"/>'s A records, straight to <paramref name="server"/>.</summary>
    public static async Task<IReadOnlyList<IPAddress>> QueryAsync(IPAddress server, string name, CancellationToken cancellationToken = default)
    {
        using var udp = new UdpClient(server.AddressFamily);
        var id = (ushort)Random.Shared.Next(ushort.MaxValue + 1);
        var query = BuildQuery(id, name);
        if (query == null)
            return [];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(QueryTimeout);
        try
        {
            await udp.SendAsync(query, new IPEndPoint(server, 53), timeout.Token);
            while (true)
            {
                var reply = await udp.ReceiveAsync(timeout.Token);
                var addresses = ParseReply(reply.Buffer, id);
                if (addresses != null)
                    return addresses;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        catch (SocketException) { }
        return [];
    }

    internal static byte[]? BuildQuery(ushort id, string name)
    {
        var labels = name.TrimEnd('.').Split('.');
        if (labels.Any(l => l.Length is 0 or > 63 || l.Any(c => c > 127)))
            return null;
        var data = new List<byte> { (byte)(id >> 8), (byte)id, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in labels)
        {
            data.Add((byte)label.Length);
            data.AddRange(label.Select(c => (byte)c));
        }
        data.AddRange([0, 0, 1, 0, 1]);     // end of name, type A, class IN
        return [.. data];
    }

    /// <summary>The A records in a reply to query <paramref name="id"/>, or null if it isn't that reply.</summary>
    internal static IReadOnlyList<IPAddress>? ParseReply(byte[] data, ushort id)
    {
        if (data.Length < 12 || (data[0] << 8 | data[1]) != id || (data[2] & 0x80) == 0)
            return null;
        var result = new List<IPAddress>();
        if ((data[3] & 0x0f) != 0)
            return result;                  // NXDOMAIN and the like
        var questions = data[4] << 8 | data[5];
        var answers = data[6] << 8 | data[7];
        var at = 12;
        try
        {
            for (var i = 0; i < questions; i++)
                at = SkipName(data, at) + 4;
            for (var i = 0; i < answers; i++)
            {
                at = SkipName(data, at);
                var type = data[at] << 8 | data[at + 1];
                var length = data[at + 8] << 8 | data[at + 9];
                at += 10;
                if (type == 1 && length == 4)
                    result.Add(new IPAddress(data.AsSpan(at, 4)));
                at += length;
            }
        }
        catch (IndexOutOfRangeException) { }
        catch (ArgumentOutOfRangeException) { }
        return result;
    }

    private static int SkipName(byte[] data, int at)
    {
        while (true)
        {
            var length = data[at];
            if (length == 0)
                return at + 1;
            if ((length & 0xc0) == 0xc0)
                return at + 2;              // a pointer ends the name
            at += length + 1;
        }
    }
}
