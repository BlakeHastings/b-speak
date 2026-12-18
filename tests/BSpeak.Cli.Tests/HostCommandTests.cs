using System.Net;
using BSpeak.Domain;
using BSpeak.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BSpeak.Cli.Tests;

/// <summary><c>host post</c> on a host that is already running: what it can still honor, and what it refuses.</summary>
public class RunningHostConflictTests
{
    private static string? Conflict(bool audioOff = true, bool shared = false, int sharedPort = 0, int localPort = 50000, bool network = false, bool noAudio = false, int? port = null) =>
        Cli.RunningHostConflict(audioOff, shared, sharedPort, localPort, network, noAudio, port);

    [Fact]
    public void Nothing_asked_is_no_conflict() => Assert.Null(Conflict());

    [Fact]
    public void Network_can_always_be_honored() => Assert.Null(Conflict(network: true));

    [Fact]
    public void No_audio_on_a_host_with_audio_is_refused() => Assert.Contains("--no-audio", Conflict(audioOff: false, noAudio: true));

    [Fact]
    public void No_audio_on_a_host_without_audio_is_fine() => Assert.Null(Conflict(audioOff: true, noAudio: true));

    [Fact]
    public void The_port_it_already_has_is_fine()
    {
        Assert.Null(Conflict(port: 50000));
        Assert.Null(Conflict(shared: true, sharedPort: 47474, port: 47474));
        Assert.Null(Conflict(port: 0));
    }

    [Fact]
    public void Another_port_on_a_local_host_is_refused_unless_it_is_being_shared_there()
    {
        Assert.Contains("--port applies only when a host starts", Conflict(port: 6000));
        Assert.Null(Conflict(network: true, port: 6000)); // shares it on 6000
    }

    [Fact]
    public void Another_port_on_a_shared_host_is_refused() =>
        Assert.Contains("shared on port 47474", Conflict(shared: true, sharedPort: 47474, network: true, port: 6000));
}

public class HostPatchArgsTests
{
    private static string Body(params string[] argv) => Json.Of(Cli.HostPatchBody(Args.Parse(["host", "patch", .. argv])));

    [Theory]
    [InlineData("on", true)]
    [InlineData("off", false)]
    [InlineData("true", true)]
    [InlineData("stop", false)]
    public void Network_takes_on_or_off(string value, bool on) => Assert.Contains($"\"network\": {(on ? "true" : "false")}", Body("--network", value));

    [Fact]
    public void A_bare_network_flag_means_on() => Assert.Contains("\"network\": true", Body("--network"));

    [Fact]
    public void The_equals_form_works() => Assert.Contains("\"network\": false", Body("--network=off"));

    [Fact]
    public void A_port_goes_with_on() => Assert.Contains("\"port\": 6000", Body("--network", "on", "--port", "6000"));

    [Fact]
    public void A_port_with_off_is_a_usage_error() => Assert.Throws<UsageException>(() => Body("--network", "off", "--port", "6000"));

    [Fact]
    public void Nothing_to_change_is_a_usage_error() => Assert.Throws<UsageException>(() => Body());

    [Fact]
    public void Anything_but_on_or_off_is_a_usage_error() => Assert.Throws<UsageException>(() => Body("--network", "maybe"));
}

public class NetworkSharingTests
{
    private static NetworkSharing Sharing(BSpeakConfig config, int localPort) =>
        new(config, null, (_, _) => throw new InvalidOperationException("must not listen"), _ => throw new InvalidOperationException("must not announce"), NullLogger.Instance) { LocalPort = localPort };

    [Fact]
    public async Task It_is_off_until_turned_on_and_off_again_is_a_no_op()
    {
        var sharing = Sharing(new BSpeakConfig { Room = { Name = "Desk" } }, 50000);
        Assert.Equal(new NetworkStatus(false, "Desk", 0, []).Enabled, sharing.Status.Enabled);
        Assert.Equal("Desk", sharing.Status.Name);
        await sharing.StopAsync();
        Assert.False(sharing.Status.Enabled);
    }

    [Fact]
    public async Task It_refuses_the_port_this_machine_uses_for_its_own_commands()
    {
        var sharing = Sharing(new BSpeakConfig(), 6000);
        var refused = await Assert.ThrowsAsync<DomainViolation>(() => sharing.StartAsync(6000));
        Assert.Equal("network-port-taken", refused.Code);
        Assert.False(sharing.Status.Enabled);
    }

    [Fact]
    public async Task It_refuses_a_bad_discovery_port_before_listening()
    {
        var sharing = Sharing(new BSpeakConfig { Host = { DiscoveryPort = 0 } }, 50000);
        Assert.Equal("discovery-port-invalid", (await Assert.ThrowsAsync<DomainViolation>(() => sharing.StartAsync(6000))).Code);
    }
}

/// <summary>The servers' shared middleware: when a server is about to stop, its long polls end at once with network-off.</summary>
public class ClosingServerTests
{
    [Fact]
    public async Task A_long_poll_ends_with_network_off_when_the_server_closes()
    {
        using var closing = new CancellationTokenSource();
        var app = HostApp.Build("http://127.0.0.1:0", NullLoggerFactory.Instance, closing.Token,
            api => api.MapGet("/wait", async (HttpContext ctx) => { await Task.Delay(TimeSpan.FromSeconds(50), ctx.RequestAborted); return "late"; }));
        await app.StartAsync();
        try
        {
            var port = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            var poll = http.GetAsync("/api/wait");
            await Task.Delay(300);
            var started = DateTime.UtcNow;
            closing.Cancel();
            using var response = await poll.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Contains("network-off", await response.Content.ReadAsStringAsync());
            // New requests are turned away the same way until the server stops.
            using var after = await http.GetAsync("/api/wait");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, after.StatusCode);
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); }
    }
}
