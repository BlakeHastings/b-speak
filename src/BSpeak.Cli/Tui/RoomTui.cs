using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using BSpeak.Cli.Ui;
using BSpeak.Host;

namespace BSpeak.Cli.Tui;

/// <summary>
/// <c>bspeak room tui</c>: a live view of the room. Replays the host's event log into a
/// <see cref="RoomScreen"/>, follows it with long polls, and redraws a few times a second.
/// Never starts a host; it waits for one and starts over when the host restarts.
/// </summary>
public static class RoomTui
{
    /// <summary>Prints one frame as plain text and exits: for agents, scripts, and terminals without ANSI.</summary>
    public static async Task<int> OnceAsync(int width = 100, int height = 30)
    {
        // A remote room reports why it could not be reached; the local host is simply not running.
        var client = HostClient.Target is not null
            ? await HostClient.ConnectAsync()
            : await HostClient.TryExistingAsync() ?? throw new HostUnavailableException("The b-speak host is not running.");
        var screen = new RoomScreen { Volume = await VolumeAsync(client), Remote = HostClient.Target?.ToString() };
        while (true)
        {
            var (code, body) = await client.RawAsync(HttpMethod.Get, $"/api/events?after={screen.Cursor}");
            if (code != HttpStatusCode.OK) return client.Print(code, body);
            using var events = JsonDocument.Parse(body);
            if (events.RootElement.GetArrayLength() == 0) break;
            foreach (var e in events.RootElement.EnumerateArray())
                screen.Apply(e.GetProperty("seq").GetInt64(), e.GetProperty("at").GetDateTimeOffset(), e.GetProperty("type").GetString()!, e.GetProperty("data"));
        }
        var (hostCode, hostBody) = await client.RawAsync(HttpMethod.Get, "/api/host");
        if (hostCode != HttpStatusCode.OK) return client.Print(hostCode, hostBody);
        using (var host = JsonDocument.Parse(hostBody)) screen.Sync(host.RootElement);
        PrintPlain(screen.Render(DateTimeOffset.Now, width, height, Term.Out.Glyphs));
        return ExitCodes.Ok;
    }

    /// <summary><c>room tui --demo --once [--at &lt;seconds&gt;]</c>: one plain frame of the demo, as a script would see it.</summary>
    public static int DemoOnce(double at, int width = 100, int height = 30)
    {
        PrintPlain(RoomDemo.At(at).Render(RoomDemo.Start.AddSeconds(at), width, height, Term.Out.Glyphs));
        return ExitCodes.Ok;
    }

    private static void PrintPlain(List<Line> rows)
    {
        var text = rows.SkipLast(1).Select(r => r.Plain.TrimEnd()).ToList();
        while (text.Count > 0 && text[^1].Length == 0) text.RemoveAt(text.Count - 1);
        text.ForEach(Console.WriteLine);
    }

    public static async Task<int> RunAsync()
    {
        var screen = new RoomScreen { Disconnected = "Looking for the b-speak host...", Remote = HostClient.Target?.ToString() };
        var gate = new object();
        var dirty = new SemaphoreSlim(0);
        using var stop = new CancellationTokenSource();
        HostClient? client = null;
        return await ShowAsync(screen, gate, dirty, stop, () => DateTimeOffset.Now,
            () => FollowAsync(screen, gate, dirty, c => client = c, stop.Token),
            key => OnKeyAsync(key, screen, gate, client),
            () => { if (HostClient.Target is null) screen.Volume = Preferences.Load().Volume; });
    }

    /// <summary>
    /// <c>room tui --demo</c>: the scripted room, drawn by the same loop as the real one, with no host and no audio.
    /// Space pauses, r starts over, q quits.
    /// </summary>
    public static async Task<int> DemoAsync()
    {
        var gate = new object();
        var dirty = new SemaphoreSlim(0);
        using var stop = new CancellationTokenSource();
        var screen = RoomDemo.At(0);
        var played = 0.0;
        var paused = false;

        void Restart()
        {
            screen.Clear();
            screen.Remote = null;
            screen.Disconnected = null;
            RoomDemo.Play(screen, 0, 0);
            played = 0;
        }

        return await ShowAsync(screen, gate, dirty, stop, () => RoomDemo.Start.AddSeconds(played),
            async () =>
            {
                var clock = Stopwatch.StartNew();
                var last = TimeSpan.Zero;
                while (!stop.IsCancellationRequested)
                {
                    await Delay(TimeSpan.FromMilliseconds(50), stop.Token);
                    var elapsed = clock.Elapsed;
                    lock (gate)
                    {
                        if (!paused)
                        {
                            var from = played;
                            played += (elapsed - last).TotalSeconds;
                            if (played >= RoomDemo.Length) Restart();
                            else RoomDemo.Play(screen, from, played);
                        }
                    }
                    last = elapsed;
                }
            },
            key =>
            {
                lock (gate)
                {
                    if (key.KeyChar == ' ') paused = !paused;
                    else if (key.KeyChar is 'r' or 'R') Restart();
                }
                return Task.CompletedTask;
            },
            () => { });
    }

    /// <summary>
    /// Owns the terminal while the view is up: the alternate screen, a hidden cursor, a redraw about seven times a
    /// second (the animations come from the clock, not from the host), and keys. Restores the terminal on the way out.
    /// </summary>
    private static async Task<int> ShowAsync(RoomScreen screen, object gate, SemaphoreSlim dirty, CancellationTokenSource stop,
        Func<DateTimeOffset> clock, Func<Task> background, Func<ConsoleKeyInfo, Task> onKey, Action beforeFrame)
    {
        if (Console.IsOutputRedirected || Console.IsInputRedirected)
            throw new UsageException("bspeak room tui needs an interactive terminal (or pass --once for a single plain-text frame).");
        Term.EnableVt();
        var caps = Term.Out;

        Console.TreatControlCAsInput = true;
        Console.Write("\x1b[?1049h\x1b[?25l\x1b[2J");
        try
        {
            var work = background();
            var keys = KeysAsync(dirty, stop, onKey);
            var lastSize = (0, 0);
            while (!stop.IsCancellationRequested)
            {
                var size = (Term.WindowWidth, WindowHeight());
                if (size != lastSize) { Console.Write("\x1b[2J"); lastSize = size; }
                List<Line> rows;
                lock (gate)
                {
                    beforeFrame();
                    rows = screen.Render(clock(), size.Item1 - 1, size.Item2, caps.Glyphs);
                }
                Draw(rows, caps, size.Item1, size.Item2);
                try { await dirty.WaitAsync(TimeSpan.FromMilliseconds(140), stop.Token); }
                catch (OperationCanceledException) { }
            }
            await Task.WhenAll(work, keys).WaitAsync(TimeSpan.FromSeconds(2)).ContinueWith(_ => { });
        }
        finally
        {
            Console.Write("\x1b[0m\x1b[?25h\x1b[?1049l");
            Console.TreatControlCAsInput = false;
        }
        return ExitCodes.Ok;
    }

    private static int WindowHeight()
    {
        try { return Math.Max(4, Console.WindowHeight); }
        catch (IOException) { return 24; }
    }

    /// <summary>Connects, replays the log, then follows it. Starts over from nothing if the host restarts.</summary>
    private static async Task FollowAsync(RoomScreen screen, object gate, SemaphoreSlim dirty, Action<HostClient?> connected, CancellationToken ct)
    {
        var seenHost = false;
        while (!ct.IsCancellationRequested)
        {
            var client = await HostClient.TryExistingAsync();
            if (client is null)
            {
                lock (gate) screen.Disconnected = seenHost
                    ? "The b-speak host stopped. It starts again with any bspeak command, for example when an agent joins."
                    : HostClient.Target is { } remote ? $"No b-speak room answers for '{remote}' yet. Trying again." : "The b-speak host is not running. It starts with any bspeak command, for example when an agent joins.";
                dirty.Release();
                await Delay(TimeSpan.FromSeconds(1), ct);
                continue;
            }

            int? pid = null;
            try
            {
                lock (gate) screen.Clear();
                connected(client);
                seenHost = true;
                while (!ct.IsCancellationRequested)
                {
                    var (hostCode, hostBody) = await client.RawAsync(HttpMethod.Get, "/api/host");
                    if (hostCode != HttpStatusCode.OK) break;
                    using var host = JsonDocument.Parse(hostBody);
                    var hostPid = host.RootElement.GetProperty("pid").GetInt32();
                    if (pid is { } known && known != hostPid) break; // a different host: start over
                    pid = hostPid;

                    long cursor;
                    var volume = client.IsRemote ? await VolumeAsync(client) : (int?)null; // a remote room's volume lives there
                    lock (gate) { screen.Disconnected = null; screen.Sync(host.RootElement); cursor = screen.Cursor; if (volume is { } v) screen.Volume = v; }
                    dirty.Release();

                    var (code, body) = await client.RawAsync(HttpMethod.Get, $"/api/events?after={cursor}&wait=1");
                    if (code != HttpStatusCode.OK) break;
                    using var events = JsonDocument.Parse(body);
                    lock (gate)
                    {
                        foreach (var e in events.RootElement.EnumerateArray())
                            screen.Apply(e.GetProperty("seq").GetInt64(), e.GetProperty("at").GetDateTimeOffset(), e.GetProperty("type").GetString()!, e.GetProperty("data"));
                    }
                    dirty.Release();
                }
            }
            catch (HostUnavailableException) { }
            catch (JsonException) { }
            connected(null);
        }
    }

    private static async Task KeysAsync(SemaphoreSlim dirty, CancellationTokenSource stop, Func<ConsoleKeyInfo, Task> onKey)
    {
        while (!stop.IsCancellationRequested)
        {
            if (!Console.KeyAvailable) { await Delay(TimeSpan.FromMilliseconds(40), stop.Token); continue; }
            var key = Console.ReadKey(intercept: true);
            if (key.Key is ConsoleKey.Q or ConsoleKey.Escape || (key.Key == ConsoleKey.C && key.Modifiers.HasFlag(ConsoleModifiers.Control)))
            {
                stop.Cancel();
                dirty.Release();
                return;
            }
            await onKey(key);
            dirty.Release();
        }
    }

    private static async Task OnKeyAsync(ConsoleKeyInfo key, RoomScreen screen, object gate, HostClient? c)
    {
        if (c is null) return;
        try
        {
            switch (key.KeyChar)
            {
                case ' ':
                    bool on;
                    lock (gate) on = !screen.Listening;
                    await c.RawAsync(HttpMethod.Put, "/api/listening", new ListeningRequest(on, "the room view"));
                    break;
                case '+' or '=':
                    await c.RawAsync(HttpMethod.Put, "/api/volume", new VolumeStepBody("up"));
                    break;
                case '-' or '_':
                    await c.RawAsync(HttpMethod.Put, "/api/volume", new VolumeStepBody("down"));
                    break;
                case 'h' or 'H':
                    string mode;
                    lock (gate) mode = screen.Turns == "hands-up" ? "open" : "hands-up";
                    await c.RawAsync(HttpMethod.Put, "/api/turns", new TurnsModeBody(mode));
                    break;
                case 'n' or 'N':
                    await c.RawAsync(HttpMethod.Post, "/api/turns/call", new CallNextBody("the room view"));
                    break;
                case >= '1' and <= '9':
                    string? who;
                    lock (gate) who = screen.HandOrder.ElementAtOrDefault(key.KeyChar - '1');
                    if (who is not null) await c.RawAsync(HttpMethod.Post, "/api/turns/call", new CallOnRequest(who, "the room view"));
                    break;
            }
        }
        catch (HostUnavailableException) { }
    }

    /// <summary>The playback volume: from this machine's preferences, or from the room when it is remote.</summary>
    private static async Task<int> VolumeAsync(HostClient client)
    {
        if (!client.IsRemote) return Preferences.Load().Volume;
        var (code, body) = await client.RawAsync(HttpMethod.Get, "/api/volume");
        if (code != HttpStatusCode.OK) return 100;
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("volume").GetInt32();
    }

    private static async Task Delay(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Writes a whole frame at once, inside a synchronized update where the terminal supports one, each row cut to
    /// the window width so nothing wraps or scrolls. Rows are overwritten in place, never cleared first: no flicker.
    /// </summary>
    private static void Draw(List<Line> rows, Caps caps, int width, int height)
    {
        var sb = new StringBuilder("\x1b[?2026h\x1b[H");
        var count = Math.Min(rows.Count, Math.Max(1, height));
        for (var r = 0; r < count; r++)
        {
            sb.Append(Ansi.Render(rows[r], caps, Math.Max(0, width - 1))).Append("\x1b[K");
            if (r < count - 1) sb.Append("\r\n");
        }
        sb.Append("\x1b[J\x1b[?2026l");
        Console.Out.Write(sb.ToString());
        Console.Out.Flush();
    }
}
