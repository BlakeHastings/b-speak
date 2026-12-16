using System.Net;
using System.Text.Json;

namespace BSpeak.Cli.Ui;

/// <summary>What the welcome says about the room.</summary>
/// <param name="Running">A host answered.</param>
/// <param name="Where">Where the room is: null for this machine, else the remote room as the user named it.</param>
/// <param name="Agents">Who is in it.</param>
/// <param name="Shared">This machine's room is in network mode, under this name.</param>
public sealed record RoomSummary(bool Running, string? Where = null, IReadOnlyList<string>? Agents = null, bool Listening = true, string? Shared = null)
{
    /// <summary>Asks the host, never starting one, and gives up after a couple of seconds.</summary>
    public static async Task<RoomSummary> FetchAsync()
    {
        var where = HostClient.Target?.ToString();
        try
        {
            var client = await HostClient.TryExistingAsync().WaitAsync(TimeSpan.FromSeconds(2));
            if (client is null) return new RoomSummary(false, where);
            var (code, body) = await client.RawAsync(HttpMethod.Get, "/api/host").WaitAsync(TimeSpan.FromSeconds(2));
            if (code != HttpStatusCode.OK) return new RoomSummary(false, where);
            using var doc = JsonDocument.Parse(body);
            var room = doc.RootElement.GetProperty("room");
            var agents = room.GetProperty("participants").EnumerateArray().Select(p => p.GetProperty("name").GetString()!).ToList();
            var shared = doc.RootElement.TryGetProperty("network", out var n) && n.GetProperty("enabled").GetBoolean() ? n.GetProperty("name").GetString() : null;
            return new RoomSummary(true, where, agents, room.GetProperty("listening").GetBoolean(), shared);
        }
        catch (Exception ex) when (ex is TimeoutException or HostUnavailableException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return new RoomSummary(false, where);
        }
    }
}

/// <summary>Bare <c>bspeak</c>: the mark, the version, the room, and the few commands a person needs.</summary>
public static class Welcome
{
    public static List<Line> Render(Caps caps, string version, int seed, RoomSummary room)
    {
        var g = caps.Glyphs;
        var rows = new List<Line>();
        if (caps.Live)
        {
            var mark = Mark.Render(seed, caps);
            rows.Add(new Line(new Seg("  ")).Add(mark[0]).Add("   ").Add("b-speak", Theme.Bold).Add($" {version}", Theme.Muted));
            rows.Add(new Line(new Seg("  ")).Add(mark[1]).Add("   ").Add("Talk with your coding agents by voice."));
        }
        else
        {
            rows.Add(new Line(new Seg("b-speak", Theme.Bold), new Seg($" {version}", Theme.Muted)));
            rows.Add(new Line(new Seg("Talk with your coding agents by voice.")));
        }
        rows.Add(new Line());

        var status = new Line(new Seg("  Room  ", Theme.Heading));
        var place = room.Where is null ? "this machine" : $"the room at {room.Where}";
        if (!room.Running)
        {
            status.Add($"{g.Off} ", Theme.Muted).Add(room.Where is null ? "not running. It starts when an agent joins." : $"no answer from {room.Where}.", Theme.Muted);
        }
        else
        {
            var agents = room.Agents ?? [];
            status.Add($"{g.On} ", room.Listening ? Theme.Ok : Theme.Warn).Add($"running on {place}", Theme.Text);
            if (room.Shared is { } shared) status.Add($", shared as {shared}", Theme.Muted);
            rows.Add(status);
            status = new Line(new Seg("        "));
            if (agents.Count == 0) status.Add("no agents yet", Theme.Muted);
            else
            {
                status.Add($"{agents.Count} {(agents.Count == 1 ? "agent" : "agents")}: ", Theme.Muted);
                for (var i = 0; i < agents.Count; i++)
                    status.Add(agents[i], Theme.Agent(i)).Add(i < agents.Count - 1 ? ", " : "", Theme.Muted);
            }
            status.Add(room.Listening ? "" : $"  {g.Dot} not listening", Theme.Warn);
        }
        rows.Add(status.Fit(Math.Min(Help.MaxWidth, caps.Width), g));
        rows.Add(new Line());

        rows.Add(new Line(new Seg("  Start here", Theme.Heading)));
        (string Command, string What)[] start =
        [
            ("bspeak setup", "download the models, check they work"),
            ("bspeak skill install --claude", "give Claude Code the b-speak skill"),
            ("bspeak room tui", "watch the room live"),
            ("bspeak help", "every command"),
        ];
        var pad = start.Max(s => s.Command.Length) + 3;
        foreach (var (command, what) in start)
            rows.Add(new Line(new Seg("    "), new Seg(command.PadRight(pad), Theme.Command), new Seg(what, Theme.Muted)).Fit(Math.Min(Help.MaxWidth, caps.Width), g));
        return rows;
    }
}
