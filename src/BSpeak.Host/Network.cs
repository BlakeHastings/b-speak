using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace BSpeak.Host;

/// <summary>Network mode (the <c>host</c> section of config.json).</summary>
public sealed class HostSettings
{
    /// <summary>
    /// Listen on every interface instead of localhost only, and answer discovery queries, so agents on other
    /// machines can join. There is no authentication: anyone who can reach the port can join, read what is said
    /// and speak. Off by default; <c>bspeak host post --network</c> shares one run, and <c>bspeak host patch --network on</c> shares a host that is already running.
    /// </summary>
    public bool Network { get; set; }

    /// <summary>
    /// The UDP port this host answers discovery queries on in network mode. Leave it at
    /// <see cref="RoomNetwork.DiscoveryPort"/> unless that port is taken on this machine: clients broadcast to one
    /// port, so a host on another port is found only by clients whose <c>client.discoveryPort</c> (or
    /// <c>room list --discovery-port</c>) matches it.
    /// </summary>
    public int DiscoveryPort { get; set; } = RoomNetwork.DiscoveryPort;
}

/// <summary>Which room this machine's commands go to (the <c>client</c> section of config.json).</summary>
public sealed class ClientSettings
{
    /// <summary>
    /// A room on another machine: a room name, a machine name, or host:port. Used when neither <c>--room</c> nor
    /// <c>BSPEAK_ROOM</c> is set. Null or empty means this machine's own host.
    /// </summary>
    public string? Room { get; set; }

    /// <summary>
    /// The UDP port discovery queries go to, for <c>room list</c> and for finding a room by name. It must match the
    /// host's <c>host.discoveryPort</c>; both default to <see cref="RoomNetwork.DiscoveryPort"/>.
    /// </summary>
    public int DiscoveryPort { get; set; } = RoomNetwork.DiscoveryPort;
}

/// <summary>Constants and helpers shared by the host's network mode and remote clients.</summary>
public static class RoomNetwork
{
    /// <summary>The TCP port a host in network mode listens on unless <c>port</c> or <c>--port</c> says otherwise.</summary>
    public const int DefaultPort = 47474;

    /// <summary>The UDP port discovery uses unless <c>host.discoveryPort</c> and <c>client.discoveryPort</c> say otherwise.</summary>
    public const int DiscoveryPort = 47474;

    /// <summary>True for a port a UDP socket can bind and send to.</summary>
    public static bool IsPort(int port) => port is >= 1 and <= 65535;

    /// <summary>
    /// True when a request came from this machine over loopback. Requests to the machine's own LAN address count
    /// as remote: only a client that used 127.0.0.1 or ::1 is local. A null address (no network peer) is local.
    /// </summary>
    public static bool IsLocalCaller(IPAddress? remote)
    {
        if (remote is null) return true;
        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        return IPAddress.IsLoopback(remote);
    }

    /// <summary>This machine's IPv4 addresses on interfaces that are up, leaving out loopback and link-local.</summary>
    public static IReadOnlyList<IPAddress> LanAddresses() =>
        Unicast().Where(u => !IsLinkLocal(u.Address)).Select(u => u.Address).Distinct().ToList();

    /// <summary>Where a discovery query goes: every interface's subnet broadcast address, then the limited broadcast.</summary>
    internal static IReadOnlyList<IPAddress> BroadcastAddresses()
    {
        var targets = new List<IPAddress>();
        foreach (var u in Unicast())
        {
            if (u.IPv4Mask is not { } mask || mask.Equals(IPAddress.Any)) continue;
            var a = u.Address.GetAddressBytes();
            var m = mask.GetAddressBytes();
            var b = new byte[4];
            for (var i = 0; i < 4; i++) b[i] = (byte)(a[i] | ~m[i]);
            targets.Add(new IPAddress(b));
        }
        targets.Add(IPAddress.Broadcast);
        return targets.Distinct().ToList();
    }

    private static IEnumerable<UnicastIPAddressInformation> Unicast()
    {
        NetworkInterface[] interfaces;
        try { interfaces = NetworkInterface.GetAllNetworkInterfaces(); }
        catch (NetworkInformationException) { yield break; }
        foreach (var nic in interfaces)
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            UnicastIPAddressInformationCollection addresses;
            try { addresses = nic.GetIPProperties().UnicastAddresses; }
            catch (NetworkInformationException) { continue; }
            foreach (var u in addresses)
                if (u.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(u.Address)) yield return u;
        }
    }

    private static bool IsLinkLocal(IPAddress ip) => ip.GetAddressBytes() is [169, 254, ..];

    internal static string Show(IPAddress ip, int port) =>
        ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ip}]:{port}" : $"{ip}:{port}";
}

/// <summary>
/// The room a client asked for with <c>--room</c>, <c>BSPEAK_ROOM</c> or <c>client.room</c>: a room or machine name
/// (<see cref="Port"/> null), or an explicit host and port.
/// </summary>
public sealed record RoomTarget(string Host, int? Port)
{
    /// <summary>The host as an IP address, when it is one.</summary>
    public IPAddress? Address => IPAddress.TryParse(Host, out var ip) ? ip : null;

    public override string ToString() => Port is { } p ? (Host.Contains(':') ? $"[{Host}]:{p}" : $"{Host}:{p}") : Host;

    /// <summary>
    /// Parses a room target. Null, empty or <c>local</c> means this machine's own host and returns null.
    /// Accepts <c>name</c>, <c>name:port</c>, <c>1.2.3.4</c>, <c>1.2.3.4:port</c>, a bare IPv6 address,
    /// <c>[v6]:port</c>, and any of those after <c>http://</c>.
    /// </summary>
    /// <exception cref="FormatException">The value cannot name a room.</exception>
    public static RoomTarget? Parse(string? value)
    {
        var v = value?.Trim() ?? "";
        if (v.Length == 0 || v.Equals("local", StringComparison.OrdinalIgnoreCase)) return null;
        if (v.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            throw new FormatException($"'{value}': b-speak rooms use plain http (there is no TLS yet).");
        if (v.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) v = v[7..];
        v = v.TrimEnd('/');
        if (v.Length == 0) throw new FormatException($"'{value}' does not name a room.");

        if (v.StartsWith('['))
        {
            var close = v.IndexOf(']');
            if (close < 0 || !IPAddress.TryParse(v[1..close], out var ip6) || ip6.AddressFamily != AddressFamily.InterNetworkV6)
                throw new FormatException($"'{value}' is not a valid [IPv6 address]:port.");
            var rest = v[(close + 1)..];
            if (rest.Length == 0) return new RoomTarget(v[1..close], null);
            if (rest[0] != ':') throw new FormatException($"'{value}': expected :port after the address.");
            return new RoomTarget(v[1..close], ParsePort(rest[1..], value));
        }

        var colons = v.Count(c => c == ':');
        if (colons > 1)
            return IPAddress.TryParse(v, out var bare) && bare.AddressFamily == AddressFamily.InterNetworkV6
                ? new RoomTarget(v, null)
                : throw new FormatException($"'{value}' is not a valid address. Write an IPv6 address with a port as [address]:port.");
        if (colons == 1)
        {
            var i = v.IndexOf(':');
            if (i == 0) throw new FormatException($"'{value}' has a port but no host.");
            return new RoomTarget(v[..i], ParsePort(v[(i + 1)..], value));
        }
        return new RoomTarget(v, null);
    }

    private static int ParsePort(string text, string? whole) =>
        int.TryParse(text, out var port) && port is > 0 and <= 65535
            ? port
            : throw new FormatException($"'{whole}': the port must be a number from 1 to 65535.");
}

/// <summary>Where a remote room was found, and how.</summary>
public sealed record RoomEndpoint(IPAddress Address, int Port, string Via)
{
    public Uri BaseUri => new($"http://{RoomNetwork.Show(Address, Port)}");
    public override string ToString() => RoomNetwork.Show(Address, Port);
}

/// <summary>The outcome of asking an address whether a b-speak host answers there.</summary>
public sealed record ProbeResult(bool Ok, string Detail);

/// <summary>No b-speak host answered for a remote target. The message names everything that was tried.</summary>
public sealed class RoomUnreachableException(string message) : Exception(message);

/// <summary>
/// Turns a <see cref="RoomTarget"/> into an address and port. The order, also documented in docs/architecture.md:
/// <list type="number">
/// <item>An explicit port (<c>host:port</c>): the host is looked up (unless it is an IP address) and every address
/// is tried at that port. Nothing else.</item>
/// <item>An IP address without a port: that address at <see cref="RoomNetwork.DefaultPort"/>, then a discovery
/// query for a room answering from that address on another port.</item>
/// <item>A name: a discovery query for a room with that name (case does not matter) wins; otherwise the name is
/// looked up as a machine or DNS name and its addresses are tried at the default port. The lookup runs alongside
/// the query, so a slow lookup costs nothing when discovery answers.</item>
/// </list>
/// Every address a name resolves to is tried at once, IPv4 and IPv6 alike, and the first that answers is used,
/// so a name whose first address is unreachable still connects.
/// </summary>
public sealed class RoomResolver(
    Func<string, CancellationToken, Task<IPAddress[]>> lookup,
    Func<IPEndPoint, CancellationToken, Task<ProbeResult>> probe,
    Func<TimeSpan, Func<DiscoveredRoom, bool>, CancellationToken, Task<IReadOnlyList<DiscoveredRoom>>> discover,
    int discoveryPort = RoomNetwork.DiscoveryPort)
{
    /// <summary>How long a name waits for a discovery answer before falling back to a machine name lookup.</summary>
    public static readonly TimeSpan DiscoveryWait = TimeSpan.FromMilliseconds(800);

    /// <summary>The resolver over the real network: DNS, an HTTP health check and UDP discovery.</summary>
    public static RoomResolver Default { get; } = Over(RoomNetwork.DiscoveryPort);

    /// <summary>The resolver over the real network, with discovery queries going to <paramref name="discoveryPort"/>.</summary>
    public static RoomResolver Over(int discoveryPort) => new(
        (host, ct) => Dns.GetHostAddressesAsync(host, ct),
        ProbeAsync,
        (timeout, enough, ct) => Discovery.QueryAsync(timeout, enough, ct, discoveryPort),
        discoveryPort);

    /// <exception cref="RoomUnreachableException">Nothing answered; the message lists what was tried.</exception>
    public async Task<RoomEndpoint> ResolveAsync(RoomTarget target, CancellationToken ct = default)
    {
        var tried = new List<string>();

        if (target.Port is { } port)
        {
            var addresses = target.Address is { } ip ? [ip] : await LookupAsync(target.Host, tried, ct);
            if (await FirstAnsweringAsync(addresses, port, tried, ct) is { } hit) return new RoomEndpoint(hit, port, $"{target} as given");
            throw Unreachable(target, tried);
        }

        if (target.Address is { } literal)
        {
            if (await FirstAnsweringAsync([literal], RoomNetwork.DefaultPort, tried, ct) is { } hit)
                return new RoomEndpoint(hit, RoomNetwork.DefaultPort, $"{target} at the default port");
            var rooms = await discover(DiscoveryWait, r => SameAddress(r, literal), ct);
            if (rooms.FirstOrDefault(r => SameAddress(r, literal)) is { } room)
                return new RoomEndpoint(literal, room.Port, $"room '{room.Name}' found on the local network");
            tried.Add($"a room answering from {literal} on the local network: {Heard(rooms)}");
            throw Unreachable(target, tried);
        }

        var lookingUp = LookupQuietlyAsync(target.Host, ct);
        var found = await discover(DiscoveryWait, r => Named(r, target.Host), ct);
        if (found.FirstOrDefault(r => Named(r, target.Host)) is { } named && IPAddress.TryParse(named.Address, out var at))
            return new RoomEndpoint(at, named.Port, $"room '{named.Name}' found on the local network");
        tried.Add($"a room named '{target.Host}' on the local network: {Heard(found)}");

        var (resolved, error) = await lookingUp;
        if (error is not null)
        {
            tried.Add($"'{target.Host}' as a machine name: {error}");
            throw Unreachable(target, tried);
        }
        if (await FirstAnsweringAsync(resolved, RoomNetwork.DefaultPort, tried, ct) is { } machine)
            return new RoomEndpoint(machine, RoomNetwork.DefaultPort, $"machine '{target.Host}' at the default port");
        throw Unreachable(target, tried);
    }

    private static bool Named(DiscoveredRoom room, string name) => string.Equals(room.Name, name, StringComparison.OrdinalIgnoreCase);

    private static bool SameAddress(DiscoveredRoom room, IPAddress ip) =>
        IPAddress.TryParse(room.Address, out var a) && Normal(a).Equals(Normal(ip));

    private static IPAddress Normal(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    private static string Heard(IReadOnlyList<DiscoveredRoom> rooms) => rooms.Count == 0
        ? $"no rooms answered within {DiscoveryWait.TotalSeconds:0.#} s"
        : $"heard only {string.Join(", ", rooms.Select(r => $"'{r.Name}' ({r.Address}:{r.Port})"))}";

    private async Task<IPAddress[]> LookupAsync(string host, List<string> tried, CancellationToken ct)
    {
        var (addresses, error) = await LookupQuietlyAsync(host, ct);
        if (error is null) return addresses;
        tried.Add($"'{host}': {error}");
        return [];
    }

    private async Task<(IPAddress[] Addresses, string? Error)> LookupQuietlyAsync(string host, CancellationToken ct)
    {
        try
        {
            var addresses = (await lookup(host, ct))
                .Where(a => a.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                .ToArray();
            return addresses.Length == 0 ? ([], "the name resolved to no addresses") : (addresses, null);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            return ([], "the name did not resolve");
        }
    }

    /// <summary>Probes every address at once and returns the first that a b-speak host answers on.</summary>
    private async Task<IPAddress?> FirstAnsweringAsync(IReadOnlyList<IPAddress> addresses, int port, List<string> tried, CancellationToken ct)
    {
        if (addresses.Count == 0) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = addresses.ToDictionary(a => (Task<ProbeResult>)probe(new IPEndPoint(a, port), cts.Token), a => a);
        var results = new Dictionary<IPAddress, ProbeResult>();
        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending.Keys);
            var address = pending[done];
            pending.Remove(done);
            var result = done.IsCompletedSuccessfully ? done.Result : new ProbeResult(false, done.Exception?.InnerException?.Message ?? "failed");
            if (result.Ok)
            {
                cts.Cancel();
                return address;
            }
            results[address] = result;
        }
        foreach (var a in addresses) tried.Add($"{RoomNetwork.Show(a, port)}: {results[a].Detail}");
        return null;
    }

    private RoomUnreachableException Unreachable(RoomTarget target, List<string> tried) => new(
        $"No b-speak room answered for '{target}'. Tried: {string.Join("; ", tried)}. " +
        $"Check that the room is shared on the network (on that machine: bspeak host patch --network on) and that its firewall allows TCP {RoomNetwork.DefaultPort} " +
        $"(and UDP {discoveryPort} for discovery).");

    /// <summary>Asks <c>/api/health</c> at an address whether a b-speak host is there.</summary>
    public static async Task<ProbeResult> ProbeAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        try
        {
            using var response = await http.GetAsync($"http://{RoomNetwork.Show(endpoint.Address, endpoint.Port)}/api/health", ct);
            if (!response.IsSuccessStatusCode) return new ProbeResult(false, $"answered {(int)response.StatusCode}, not a b-speak host");
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return body.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
                ? new ProbeResult(true, "ok")
                : new ProbeResult(false, "answered, but not a b-speak host");
        }
        catch (HttpRequestException ex) when (ex.InnerException is SocketException s)
        {
            return new ProbeResult(false, s.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => "connection refused",
                SocketError.TimedOut => "no answer (timed out)",
                SocketError.HostUnreachable or SocketError.NetworkUnreachable => "unreachable",
                _ => s.Message,
            });
        }
        catch (HttpRequestException ex) { return new ProbeResult(false, ex.Message); }
        catch (JsonException) { return new ProbeResult(false, "answered, but not a b-speak host"); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return new ProbeResult(false, "no answer within 3 s"); }
    }
}

/// <summary>What a host in network mode says about itself in answer to a discovery query.</summary>
/// <param name="Id">Unique per host run, so one host heard on two interfaces is listed once.</param>
public sealed record RoomAnnouncement(string Id, string Name, int Port, string Version, int Participants);

/// <summary>A room heard on the local network (<c>bspeak room list</c>).</summary>
/// <param name="Address">Where the answer came from, which is where to connect.</param>
public sealed record DiscoveredRoom(string Name, string Address, int Port, string Version, int Participants)
{
    [JsonIgnore] public string Id { get; init; } = "";

    /// <summary>Other addresses the same host answered from (another network adapter), when there were any.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? OtherAddresses { get; set; }
}

/// <summary>
/// LAN discovery: a client broadcasts a small UDP query to one port (<see cref="RoomNetwork.DiscoveryPort"/> unless
/// <c>host.discoveryPort</c> and <c>client.discoveryPort</c> both say otherwise), and every
/// host in network mode answers the sender directly with its name, port, version and participant count. JSON in
/// UTF-8, one datagram each way. IPv4 broadcast only; where broadcast is blocked, name the machine or address instead.
/// </summary>
public static class Discovery
{
    private const string Tag = "bspeak";
    private const int ProtocolVersion = 1;
    private const int MaxDatagram = 4096;

    public static byte[] EncodeQuery() => Write(w =>
    {
        w.WriteString(Tag, "discover");
        w.WriteNumber("v", ProtocolVersion);
    });

    public static bool IsQuery(ReadOnlySpan<byte> datagram) =>
        Read(datagram, root => root.TryGetProperty(Tag, out var t) && t.ValueKind == JsonValueKind.String && t.GetString() == "discover");

    public static byte[] EncodeAnswer(RoomAnnouncement room) => Write(w =>
    {
        w.WriteString(Tag, "room");
        w.WriteNumber("v", ProtocolVersion);
        w.WriteString("id", room.Id);
        w.WriteString("name", room.Name);
        w.WriteNumber("port", room.Port);
        w.WriteString("version", room.Version);
        w.WriteNumber("participants", room.Participants);
    });

    /// <summary>Reads an answer, or returns null for anything that is not a well-formed one.</summary>
    public static RoomAnnouncement? DecodeAnswer(ReadOnlySpan<byte> datagram)
    {
        RoomAnnouncement? result = null;
        Read(datagram, root =>
        {
            if (!root.TryGetProperty(Tag, out var t) || t.ValueKind != JsonValueKind.String || t.GetString() != "room") return false;
            if (Text(root, "id") is not { Length: > 0 } id || Text(root, "name") is not { Length: > 0 } name) return false;
            if (!root.TryGetProperty("port", out var p) || !p.TryGetInt32(out var port) || port is < 1 or > 65535) return false;
            var participants = root.TryGetProperty("participants", out var n) && n.TryGetInt32(out var count) && count >= 0 ? count : 0;
            result = new RoomAnnouncement(id, name, port, Text(root, "version") ?? "", participants);
            return true;
        });
        return result;
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    private static byte[] Write(Action<Utf8JsonWriter> body)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            body(w);
            w.WriteEndObject();
        }
        return stream.ToArray();
    }

    private static bool Read(ReadOnlySpan<byte> datagram, Func<JsonElement, bool> check)
    {
        if (datagram.Length is 0 or > MaxDatagram) return false;
        try
        {
            var reader = new Utf8JsonReader(datagram);
            using var doc = JsonDocument.ParseValue(ref reader);
            return doc.RootElement.ValueKind == JsonValueKind.Object && check(doc.RootElement);
        }
        catch (JsonException) { return false; }
    }

    /// <summary>
    /// Broadcasts a query and collects answers until <paramref name="timeout"/>, or until <paramref name="enough"/>
    /// accepts one. A host heard on several interfaces is listed once.
    /// </summary>
    public static async Task<IReadOnlyList<DiscoveredRoom>> QueryAsync(TimeSpan timeout, Func<DiscoveredRoom, bool>? enough = null, CancellationToken ct = default, int port = RoomNetwork.DiscoveryPort)
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)) { EnableBroadcast = true };
        IgnoreConnectionResets(udp);
        var query = EncodeQuery();
        foreach (var target in RoomNetwork.BroadcastAddresses())
        {
            try { await udp.SendAsync(query, new IPEndPoint(target, port), ct); }
            catch (SocketException) { } // an interface that cannot broadcast: the others may
        }

        var found = new List<DiscoveredRoom>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            while (true)
            {
                UdpReceiveResult received;
                try { received = await udp.ReceiveAsync(cts.Token); }
                catch (SocketException) { continue; }
                if (DecodeAnswer(received.Buffer) is not { } a) continue;
                var from = received.RemoteEndPoint.Address;
                if (from.IsIPv4MappedToIPv6) from = from.MapToIPv4();
                if (found.FirstOrDefault(r => r.Id == a.Id) is { } known)
                {
                    if (known.Address != from.ToString() && known.OtherAddresses?.Contains(from.ToString()) != true)
                        (known.OtherAddresses ??= []).Add(from.ToString());
                    continue;
                }
                var room = new DiscoveredRoom(a.Name, from.ToString(), a.Port, a.Version, a.Participants) { Id = a.Id };
                found.Add(room);
                if (enough?.Invoke(room) == true) break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        return found;
    }

    /// <summary>
    /// Answers discovery queries until cancelled. Runs only in network mode. If the UDP port is taken (another host
    /// in network mode on this machine) it logs that and returns: remote agents can still join by name or address.
    /// It never takes the port from whoever holds it.
    /// </summary>
    public static async Task AnswerAsync(Func<RoomAnnouncement> announce, ILogger logger, CancellationToken ct, int port = RoomNetwork.DiscoveryPort)
    {
        UdpClient udp;
        try { udp = new UdpClient(new IPEndPoint(IPAddress.Any, port)) { EnableBroadcast = true }; }
        catch (SocketException ex)
        {
            logger.LogWarning("[network] discovery is off: UDP port {Port} is in use ({Error}). Agents can still join by machine name or address, or set host.discoveryPort to a free port.", port, ex.SocketErrorCode);
            return;
        }
        using (udp)
        {
            IgnoreConnectionResets(udp);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var received = await udp.ReceiveAsync(ct);
                    if (!IsQuery(received.Buffer)) continue;
                    await udp.SendAsync(EncodeAnswer(announce()), received.RemoteEndPoint, ct);
                }
                catch (OperationCanceledException) { return; }
                catch (SocketException) { } // one bad peer must not stop discovery for everyone else
            }
        }
    }

    /// <summary>On Windows an ICMP "port unreachable" makes the next UDP receive throw; turn that off.</summary>
    private static void IgnoreConnectionResets(UdpClient udp)
    {
        if (!OperatingSystem.IsWindows()) return;
        const int SioUdpConnReset = -1744830452;
        try { udp.Client.IOControl(SioUdpConnReset, [0, 0, 0, 0], null); } catch (SocketException) { }
    }
}
