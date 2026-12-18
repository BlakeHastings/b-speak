using BSpeak.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BSpeak.Host;

/// <summary>
/// Shares the room on the network while the host runs, and stops sharing it. The host always listens on localhost;
/// sharing adds a second listener on every interface, a separate in-process server that maps the same API onto the
/// same room, event log and audio. It exists only while sharing is on, so a host that is never shared never opens a
/// port beyond loopback. Each server sees its callers' real addresses, which the local-only checks rely on.
/// </summary>
/// <param name="build">Builds the network server for a URL; its requests are cancelled by the token when sharing stops.</param>
/// <param name="announce">What discovery answers with, given the port the network server got.</param>
public sealed class NetworkSharing(
    BSpeakConfig config,
    int? requestedPort,
    Func<string, CancellationToken, WebApplication> build,
    Func<int, RoomAnnouncement> announce,
    ILogger logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _roomName = config.RoomName();
    private WebApplication? _app;
    private CancellationTokenSource? _closing;
    private Task _discovery = Task.CompletedTask;
    private NetworkStatus _status = new(false, config.RoomName(), 0, []);

    /// <summary>The live state, as <c>host get</c> shows it.</summary>
    public NetworkStatus Status => _status;

    /// <summary>The port this machine's own commands use (host.json). Sharing cannot take it.</summary>
    public int LocalPort { get; set; }

    /// <summary>
    /// Starts sharing on <paramref name="port"/>, or the port the host was started with, or <c>port</c> in config.json,
    /// or <see cref="RoomNetwork.DefaultPort"/>. Does nothing when the room is already shared on that port.
    /// </summary>
    /// <exception cref="DomainViolation">The port is taken, or the room is already shared on another port.</exception>
    public async Task<NetworkStatus> StartAsync(int? port = null)
    {
        await _gate.WaitAsync();
        try
        {
            if (_app is not null)
            {
                if (port is { } p && p != 0 && p != _status.Port)
                    throw new DomainViolation("network-already-on", $"The room is already shared on port {_status.Port}. To move it, stop sharing first (bspeak host patch --network off), then share it on the new port.");
                return _status;
            }
            if (!RoomNetwork.IsPort(config.Host.DiscoveryPort))
                throw new DomainViolation("discovery-port-invalid", $"host.discoveryPort in config.json is {config.Host.DiscoveryPort}; it must be a UDP port from 1 to 65535 (the default is {RoomNetwork.DiscoveryPort}).");
            var want = port ?? config.ListenPort(requestedPort, network: true);
            if (want != 0 && want == LocalPort)
                throw new DomainViolation("network-port-taken", $"Port {want} is the port this host listens on for this machine, so the room cannot be shared on it while the host runs. Share it on another port (bspeak host patch --network on --port <n>), or restart the host shared: bspeak host delete, then bspeak host post --network --port {want}.");

            var closing = new CancellationTokenSource();
            // "*" binds IPv6 any in dual mode (IPv4 clients arrive as mapped addresses), or IPv4 any where IPv6 is off.
            var app = build($"http://*:{want}", closing.Token);
            try { await app.StartAsync(); }
            catch (IOException ex)
            {
                await app.DisposeAsync();
                closing.Dispose();
                throw new DomainViolation("network-port-in-use", $"b-speak could not share the room on port {want}: {ex.Message}");
            }

            var actual = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().Replace("*", "localhost")).Port;
            var lan = RoomNetwork.LanAddresses().Select(a => a.ToString()).ToList();
            logger.LogWarning("[network] NETWORK MODE IS ON, WITH NO AUTHENTICATION. Anyone who can reach this machine on TCP port {Port} can join the room, read everything that is said, and speak through its speakers. Use it only on a network you trust.", actual);
            logger.LogInformation("[network] room '{Name}' on port {Port}, addresses {Addresses}. On another machine: BSPEAK_ROOM={Name} (or a machine name, or address:port), and bspeak room list finds it{Discovery}.", _roomName, actual, lan.Count == 0 ? "none found" : string.Join(", ", lan), _roomName,
                config.Host.DiscoveryPort == RoomNetwork.DiscoveryPort ? "" : $" with --discovery-port {config.Host.DiscoveryPort}");
            _discovery = Discovery.AnswerAsync(() => announce(actual), logger, closing.Token, config.Host.DiscoveryPort);
            (_app, _closing) = (app, closing);
            return _status = new NetworkStatus(true, _roomName, actual, lan);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Stops sharing: requests waiting on the network listener end at once (remote callers get an error and exit 5), discovery
    /// stops answering, and the listener closes. Agents on other machines stay in the room until they leave or
    /// time out; their commands fail as for any room that cannot be reached. Does nothing when the room is not shared.
    /// </summary>
    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_app is not { } app) return;
            _status = new NetworkStatus(false, _roomName, 0, []);
            _closing!.Cancel();
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                try { await app.StopAsync(timeout.Token); }
                catch (OperationCanceledException) { }
            }
            await app.DisposeAsync();
            await _discovery.WaitAsync(TimeSpan.FromSeconds(2)).ContinueWith(_ => { });
            _closing.Dispose();
            (_app, _closing, _discovery) = (null, null, Task.CompletedTask);
            logger.LogInformation("[network] stopped sharing the room on the network; it is local to this machine again");
        }
        finally { _gate.Release(); }
    }
}
