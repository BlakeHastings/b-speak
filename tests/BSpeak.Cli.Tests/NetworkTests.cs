using System.Net;
using System.Net.Sockets;
using System.Text;
using BSpeak.Host;

namespace BSpeak.Cli.Tests;

public class RoomTargetParseTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("local")]
    [InlineData("LOCAL")]
    public void Nothing_or_local_means_this_machine(string? value) => Assert.Null(RoomTarget.Parse(value));

    [Theory]
    [InlineData("Desk", "Desk", null)]
    [InlineData("desk-pc.lan", "desk-pc.lan", null)]
    [InlineData("desk-pc:5000", "desk-pc", 5000)]
    [InlineData("192.168.0.148", "192.168.0.148", null)]
    [InlineData("192.168.0.148:47474", "192.168.0.148", 47474)]
    [InlineData("http://192.168.0.148:47474/", "192.168.0.148", 47474)]
    [InlineData("  Desk  ", "Desk", null)]
    [InlineData("fe80::1", "fe80::1", null)]
    [InlineData("[fe80::1]:6000", "fe80::1", 6000)]
    [InlineData("[::1]", "::1", null)]
    [InlineData("Kitchen speaker", "Kitchen speaker", null)]
    public void Parses_names_addresses_and_ports(string value, string host, int? port)
    {
        var target = RoomTarget.Parse(value)!;
        Assert.Equal(host, target.Host);
        Assert.Equal(port, target.Port);
    }

    [Theory]
    [InlineData("desk:")]
    [InlineData("desk:0")]
    [InlineData("desk:70000")]
    [InlineData("desk:http")]
    [InlineData(":47474")]
    [InlineData("[fe80::1")]
    [InlineData("[desk]:5000")]
    [InlineData("[fe80::1]5000")]
    [InlineData("a:b:c")]
    [InlineData("https://desk")]
    [InlineData("http://")]
    public void Rejects_what_cannot_name_a_room(string value) => Assert.Throws<FormatException>(() => RoomTarget.Parse(value));

    [Fact]
    public void Shows_an_ipv6_target_with_brackets() => Assert.Equal("[fe80::1]:6000", RoomTarget.Parse("[fe80::1]:6000")!.ToString());

    [Fact]
    public void The_flag_beats_the_environment_which_beats_config()
    {
        Assert.Equal("flag", Cli.TargetOf("flag", "env", () => "config")!.Host);
        Assert.Equal("env", Cli.TargetOf(null, "env", () => "config")!.Host);
        Assert.Equal("config", Cli.TargetOf(null, null, () => "config")!.Host);
        Assert.Null(Cli.TargetOf(null, null, () => null));
    }

    [Fact]
    public void Local_on_the_flag_overrides_a_remote_room_in_the_environment() =>
        Assert.Null(Cli.TargetOf("local", "Desk", () => "Desk"));

    [Fact]
    public void Config_is_not_read_when_the_flag_or_environment_says()
    {
        Assert.NotNull(Cli.TargetOf("Desk", null, () => throw new InvalidOperationException("read config")));
        Assert.NotNull(Cli.TargetOf(null, "Desk", () => throw new InvalidOperationException("read config")));
    }

    [Fact]
    public void A_bad_value_is_a_usage_error_naming_where_it_came_from()
    {
        var ex = Assert.Throws<UsageException>(() => Cli.TargetOf(null, "desk:99999", () => null));
        Assert.Contains("BSPEAK_ROOM", ex.Message);
    }
}

public class RoomResolverTests
{
    private static readonly IPAddress Lan = IPAddress.Parse("192.168.0.148");
    private static readonly IPAddress LinkLocal6 = IPAddress.Parse("fe80::7a6d:6740:66e0:7ccd");

    /// <summary>A fake network: names that resolve, endpoints where a host answers, rooms that answer discovery.</summary>
    private sealed class FakeNetwork
    {
        public Dictionary<string, IPAddress[]> Names { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<IPEndPoint> Hosts { get; } = [];
        public List<DiscoveredRoom> Rooms { get; } = [];
        public List<string> Calls { get; } = [];

        public RoomResolver Resolver => new(
            (name, _) =>
            {
                lock (Calls) Calls.Add($"lookup {name}");
                return Names.TryGetValue(name, out var a) ? Task.FromResult(a) : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));
            },
            (ep, _) =>
            {
                lock (Calls) Calls.Add($"probe {ep}");
                return Task.FromResult(Hosts.Contains(ep) ? new ProbeResult(true, "ok") : new ProbeResult(false, "connection refused"));
            },
            (_, enough, _) =>
            {
                lock (Calls) Calls.Add("discover");
                var heard = new List<DiscoveredRoom>();
                foreach (var r in Rooms) { heard.Add(r); if (enough(r)) break; }
                return Task.FromResult<IReadOnlyList<DiscoveredRoom>>(heard);
            });
    }

    private static DiscoveredRoom Room(string name, string address, int port = RoomNetwork.DefaultPort) => new(name, address, port, "1.0.0", 1) { Id = name + address };

    [Fact]
    public async Task An_explicit_address_and_port_is_used_as_given_without_discovery()
    {
        var net = new FakeNetwork();
        net.Hosts.Add(new IPEndPoint(Lan, 5000));
        var at = await net.Resolver.ResolveAsync(RoomTarget.Parse("192.168.0.148:5000")!);
        Assert.Equal(new IPEndPoint(Lan, 5000), new IPEndPoint(at.Address, at.Port));
        Assert.DoesNotContain("discover", net.Calls);
    }

    [Fact]
    public async Task A_name_with_a_port_is_looked_up_and_never_discovered()
    {
        var net = new FakeNetwork();
        net.Names["desk"] = [Lan];
        net.Hosts.Add(new IPEndPoint(Lan, 5000));
        net.Rooms.Add(Room("desk", "10.0.0.9"));
        var at = await net.Resolver.ResolveAsync(RoomTarget.Parse("desk:5000")!);
        Assert.Equal(Lan, at.Address);
        Assert.DoesNotContain("discover", net.Calls);
    }

    [Fact]
    public async Task An_address_without_a_port_uses_the_default_port()
    {
        var net = new FakeNetwork();
        net.Hosts.Add(new IPEndPoint(Lan, RoomNetwork.DefaultPort));
        var at = await net.Resolver.ResolveAsync(RoomTarget.Parse("192.168.0.148")!);
        Assert.Equal(RoomNetwork.DefaultPort, at.Port);
        Assert.DoesNotContain("discover", net.Calls);
    }

    [Fact]
    public async Task An_address_on_another_port_is_found_by_discovery()
    {
        var net = new FakeNetwork();
        net.Rooms.Add(Room("Desk", "192.168.0.148", 6100));
        var at = await net.Resolver.ResolveAsync(RoomTarget.Parse("192.168.0.148")!);
        Assert.Equal(6100, at.Port);
    }

    [Fact]
    public async Task A_discovered_room_name_wins_over_a_machine_name()
    {
        var net = new FakeNetwork();
        net.Rooms.Add(Room("Kitchen", "10.0.0.5", 6200));
        net.Names["kitchen"] = [Lan];
        net.Hosts.Add(new IPEndPoint(Lan, RoomNetwork.DefaultPort));
        var at = await net.Resolver.ResolveAsync(RoomTarget.Parse("kitchen")!);
        Assert.Equal(IPAddress.Parse("10.0.0.5"), at.Address);
        Assert.Equal(6200, at.Port);
        Assert.Contains("found on the local network", at.Via);
    }

    [Fact]
    public async Task A_machine_name_is_used_when_no_room_by_that_name_answers()
    {
        var net = new FakeNetwork();
        net.Rooms.Add(Room("Kitchen", "10.0.0.5"));
        net.Names["DESKTOP-1"] = [Lan];
        net.Hosts.Add(new IPEndPoint(Lan, RoomNetwork.DefaultPort));
        var at = await net.Resolver.ResolveAsync(RoomTarget.Parse("DESKTOP-1")!);
        Assert.Equal(Lan, at.Address);
        Assert.Contains("machine", at.Via);
    }

    [Fact]
    public async Task A_name_resolving_to_unreachable_ipv6_first_still_connects_over_ipv4()
    {
        var net = new FakeNetwork();
        net.Names["desk"] = [LinkLocal6, IPAddress.Parse("2001:db8::5"), Lan];
        net.Hosts.Add(new IPEndPoint(Lan, RoomNetwork.DefaultPort));
        var at = await net.Resolver.ResolveAsync(RoomTarget.Parse("desk")!);
        Assert.Equal(Lan, at.Address);
    }

    [Fact]
    public async Task A_name_resolving_to_ipv6_only_connects_over_ipv6()
    {
        var net = new FakeNetwork();
        net.Names["desk"] = [IPAddress.Parse("2001:db8::5")];
        net.Hosts.Add(new IPEndPoint(IPAddress.Parse("2001:db8::5"), RoomNetwork.DefaultPort));
        var at = await net.Resolver.ResolveAsync(RoomTarget.Parse("desk")!);
        Assert.Equal("http://[2001:db8::5]:47474/", at.BaseUri.ToString());
    }

    [Fact]
    public async Task Discovery_stops_at_the_first_matching_room_and_ignores_case()
    {
        var net = new FakeNetwork();
        net.Rooms.Add(Room("Other", "10.0.0.1"));
        net.Rooms.Add(Room("DESK", "10.0.0.2"));
        net.Rooms.Add(Room("desk", "10.0.0.3"));
        var at = await net.Resolver.ResolveAsync(RoomTarget.Parse("desk")!);
        Assert.Equal(IPAddress.Parse("10.0.0.2"), at.Address);
    }

    [Fact]
    public async Task Nothing_answering_names_everything_that_was_tried()
    {
        var net = new FakeNetwork();
        net.Names["desk"] = [Lan];
        net.Rooms.Add(Room("Kitchen", "10.0.0.5"));
        var ex = await Assert.ThrowsAsync<RoomUnreachableException>(() => net.Resolver.ResolveAsync(RoomTarget.Parse("desk")!));
        Assert.Contains("a room named 'desk'", ex.Message);
        Assert.Contains("'Kitchen'", ex.Message);
        Assert.Contains("192.168.0.148:47474: connection refused", ex.Message);
    }

    [Fact]
    public async Task A_name_that_does_not_resolve_says_so()
    {
        var net = new FakeNetwork();
        var ex = await Assert.ThrowsAsync<RoomUnreachableException>(() => net.Resolver.ResolveAsync(RoomTarget.Parse("nowhere")!));
        Assert.Contains("'nowhere' as a machine name: the name did not resolve", ex.Message);
        Assert.Contains("no rooms answered", ex.Message);
    }

    [Fact]
    public async Task An_explicit_port_that_does_not_answer_is_unreachable()
    {
        var net = new FakeNetwork();
        var ex = await Assert.ThrowsAsync<RoomUnreachableException>(() => net.Resolver.ResolveAsync(RoomTarget.Parse("10.0.0.9:5000")!));
        Assert.Contains("10.0.0.9:5000: connection refused", ex.Message);
    }
}

public class StopRuleTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.2")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public void Loopback_callers_may_stop_the_host(string address) => Assert.True(RoomNetwork.IsLocalCaller(IPAddress.Parse(address)));

    [Theory]
    [InlineData("192.168.0.148")]
    [InlineData("::ffff:192.168.0.148")]
    [InlineData("10.0.0.5")]
    [InlineData("fe80::1")]
    [InlineData("2001:db8::5")]
    [InlineData("0.0.0.0")]
    public void Anyone_else_may_not_even_from_this_machines_own_lan_address(string address) =>
        Assert.False(RoomNetwork.IsLocalCaller(IPAddress.Parse(address)));

    [Fact]
    public void A_request_with_no_network_peer_is_local() => Assert.True(RoomNetwork.IsLocalCaller(null));
}

public class DiscoveryMessageTests
{
    [Fact]
    public void An_answer_round_trips()
    {
        var room = new RoomAnnouncement("abc123", "Blake's Desk", 47474, "0.4.0", 3);
        Assert.Equal(room, Discovery.DecodeAnswer(Discovery.EncodeAnswer(room)));
    }

    [Fact]
    public void A_query_is_recognised_and_is_not_an_answer()
    {
        var query = Discovery.EncodeQuery();
        Assert.True(Discovery.IsQuery(query));
        Assert.Null(Discovery.DecodeAnswer(query));
    }

    [Fact]
    public void An_answer_is_not_a_query() =>
        Assert.False(Discovery.IsQuery(Discovery.EncodeAnswer(new RoomAnnouncement("a", "Desk", 1, "1", 0))));

    [Fact]
    public void The_wire_format_is_small_plain_json() =>
        Assert.Equal("""{"bspeak":"discover","v":1}""", Encoding.UTF8.GetString(Discovery.EncodeQuery()));

    [Fact]
    public void Unknown_fields_from_a_newer_host_are_ignored()
    {
        var newer = """{"bspeak":"room","v":2,"id":"x","name":"Desk","port":5000,"version":"9.0.0","participants":1,"tls":true}""";
        Assert.Equal(new RoomAnnouncement("x", "Desk", 5000, "9.0.0", 1), Discovery.DecodeAnswer(Encoding.UTF8.GetBytes(newer)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("""{"bspeak":"room","id":"x","name":"Desk"}""")]
    [InlineData("""{"bspeak":"room","id":"x","name":"Desk","port":0}""")]
    [InlineData("""{"bspeak":"room","id":"x","name":"Desk","port":70000}""")]
    [InlineData("""{"bspeak":"room","id":"x","name":"","port":5000}""")]
    [InlineData("""{"bspeak":"room","name":"Desk","port":5000}""")]
    [InlineData("""{"other":"room","id":"x","name":"Desk","port":5000}""")]
    [InlineData("""{"bspeak":"discover","v":1}""")]
    public void Garbage_is_not_an_answer(string datagram) => Assert.Null(Discovery.DecodeAnswer(Encoding.UTF8.GetBytes(datagram)));

    [Fact]
    public void An_oversized_datagram_is_ignored()
    {
        var huge = Encoding.UTF8.GetBytes("{\"bspeak\":\"discover\",\"pad\":\"" + new string('x', 5000) + "\"}");
        Assert.False(Discovery.IsQuery(huge));
    }

    [Fact]
    public void A_missing_participant_count_reads_as_zero() =>
        Assert.Equal(0, Discovery.DecodeAnswer(Encoding.UTF8.GetBytes("""{"bspeak":"room","id":"x","name":"Desk","port":5000}"""))!.Participants);
}

public class ListenPortTests
{
    [Fact]
    public void Localhost_mode_keeps_a_free_port_by_default() => Assert.Equal(0, new BSpeakConfig().ListenPort(null, network: false));

    [Fact]
    public void Network_mode_uses_the_fixed_default_port() => Assert.Equal(RoomNetwork.DefaultPort, new BSpeakConfig().ListenPort(null, network: true));

    [Fact]
    public void A_configured_or_requested_port_wins()
    {
        Assert.Equal(6000, new BSpeakConfig { Port = 6000 }.ListenPort(null, network: true));
        Assert.Equal(7000, new BSpeakConfig { Port = 6000 }.ListenPort(7000, network: true));
    }

    [Fact]
    public void The_room_is_named_after_the_machine_unless_config_names_it()
    {
        Assert.Equal(Environment.MachineName, new BSpeakConfig().RoomName());
        Assert.Equal("Desk", new BSpeakConfig { Room = { Name = " Desk " } }.RoomName());
    }
}

public class DiscoveryPortTests
{
    [Fact]
    public void Host_and_client_default_to_the_well_known_port()
    {
        var config = System.Text.Json.JsonSerializer.Deserialize<BSpeakConfig>("{}", Profile.Json)!;
        Assert.Equal(47474, config.Host.DiscoveryPort);
        Assert.Equal(47474, config.Client.DiscoveryPort);
        Assert.Equal(RoomNetwork.DiscoveryPort, new BSpeakConfig().Client.DiscoveryPort);
    }

    [Fact]
    public void Both_sides_read_their_port_from_config()
    {
        var config = System.Text.Json.JsonSerializer.Deserialize<BSpeakConfig>(
            """{ "host": { "discoveryPort": 41001 }, "client": { "discoveryPort": 41002 } }""", Profile.Json)!;
        Assert.Equal(41001, config.Host.DiscoveryPort);
        Assert.Equal(41002, config.Client.DiscoveryPort);
    }

    [Fact]
    public void The_flag_beats_config()
    {
        Assert.Equal(41001, Cli.DiscoveryPortOf(41001, () => throw new InvalidOperationException("read config")));
        Assert.Equal(41002, Cli.DiscoveryPortOf(null, () => 41002));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void A_port_out_of_range_is_a_usage_error_naming_where_it_came_from(int port)
    {
        Assert.Contains("--discovery-port", Assert.Throws<UsageException>(() => Cli.DiscoveryPortOf(port, () => 47474)).Message);
        Assert.Contains("client.discoveryPort", Assert.Throws<UsageException>(() => Cli.DiscoveryPortOf(null, () => port)).Message);
    }

    [Fact]
    public async Task An_unreachable_room_names_the_discovery_port_in_use()
    {
        var resolver = new RoomResolver(
            (_, _) => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound)),
            (_, _) => Task.FromResult(new ProbeResult(false, "connection refused")),
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredRoom>>([]),
            discoveryPort: 41003);
        var ex = await Assert.ThrowsAsync<RoomUnreachableException>(() => resolver.ResolveAsync(RoomTarget.Parse("desk")!));
        Assert.Contains("UDP 41003", ex.Message);
    }

    [Fact]
    public async Task A_host_answers_on_the_port_it_was_given_and_leaves_the_default_alone()
    {
        int port;
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0))) port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        using var stop = new CancellationTokenSource();
        var answering = Discovery.AnswerAsync(() => new RoomAnnouncement("run", "Desk", 5000, "1.0.0", 0),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, stop.Token, port);

        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        RoomAnnouncement? answer = null;
        for (var attempt = 0; attempt < 20 && answer is null; attempt++)
        {
            await client.SendAsync(Discovery.EncodeQuery(), new IPEndPoint(IPAddress.Loopback, port));
            using var wait = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            try { answer = Discovery.DecodeAnswer((await client.ReceiveAsync(wait.Token)).Buffer); }
            catch (OperationCanceledException) { }
            catch (SocketException) { }
        }
        stop.Cancel();
        await answering;
        Assert.Equal("Desk", answer?.Name);
    }
}
