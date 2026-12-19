using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace BSpeak.Cli.Tests;

/// <summary>
/// Machine output is untouched: the commands scripts/smoke.sh runs print the same JSON (and the same brief) as the
/// build before the theme, byte for byte once times, ids of processes and paths are masked. Runs the real bspeak
/// executable with stdout piped, as an agent does, against a throwaway profile with audio off.
/// </summary>
/// <remarks>
/// Fixtures/machine-output.txt was recorded from the build before the theme:
/// <c>BSPEAK_COMPAT_EXE=&lt;old bspeak.exe&gt; BSPEAK_COMPAT_WRITE=1 dotnet test --filter MachineOutput</c>.
/// </remarks>
[Collection("Processes")]
public sealed class MachineOutputTests
{
    private static readonly string[][] Script =
    [
        // Added with the command table: an unknown command is refused before anything starts the host.
        ["host", "frob"],
        ["frob"],
        ["romm", "tui"],
        // Added with checking values first: a value a command cannot use is refused before anything starts the host.
        ["volume", "put", "200"],
        ["listening", "patch", "--mode", "sometimes"],
        // Added with host post and host patch: start the host, find it running, and stop sharing a room that is not shared.
        ["host", "post"],
        ["host", "post"],
        ["host", "patch", "--network", "off"],
        // Added with the screens for people: these commands show a screen at a terminal, and keep this JSON when piped.
        ["host", "get"],
        ["version"],
        ["config", "get"],
        ["turns", "call"],
        ["participant", "post", "--name", "Atlas"],
        ["participant", "post"],
        ["participant", "post", "--name", "Nora"],
        ["utterance", "post", "Atlas, run the tests please."],
        ["utterance", "list", "--as", "Atlas", "--after", "0"],
        ["speech", "post", "Tests finished. Two failures in the parser.", "--as", "Atlas", "--reply-to", "1", "--wait"],
        ["speech", "post", "Changes:\n- parser", "--as", "Atlas"],
        ["speech", "post", "Hello.", "--as", "Bob"],
        ["utterance", "post", "Atlas, which parser?"],
        ["speech", "post", "Old answer.", "--as", "Atlas", "--reply-to", "1"],
        ["utterance", "post", "Stop listening."],
        ["listening", "get"],
        ["utterance", "post", "Atlas, are you there?"],
        ["utterance", "post", "Start listening."],
        ["listening", "get"],
        ["utterance", "list", "--as", "Nova", "--after", "2", "--wait", "--timeout", "1"],
        ["inbox", "list", "--as", "Atlas"],
        ["handoff", "post", "Fix the flaky login test.", "--as", "Atlas", "--utterance", "2"],
        ["handoff", "list", "--wait", "--timeout", "5"],
        ["handoff", "patch", "h1", "--status", "working"],
        ["handoff", "patch", "h1", "--status", "done"],
        ["handoff", "patch", "h1", "--status", "done", "--note", "Fixed. It was racing the session refresh."],
        ["handoff", "get", "h1"],
        ["inbox", "list", "--as", "Atlas", "--after", "0"],
        ["brief", "get", "--as", "Atlas"],
        ["volume", "put", "60"],
        ["volume", "put", "down"],
        ["volume", "get"],
        ["voice", "list"],
        ["participant", "list"],
        ["utterance", "post", "Hands up."],
        ["turns", "get"],
        ["speech", "post", "One thing on the schema.", "--as", "Nova", "--wait", "--timeout", "20"],
        ["speech", "post", "Another thing.", "--as", "Nova"],
        ["speech", "list", "--as", "Nova"],
        ["turns", "put", "open"],
        ["speech", "get", "s1"],
        ["event", "list", "--after", "0"],
        ["participant", "delete", "Nova"],
        ["participant", "delete", "Atlas"],
        // Against a fake release source (FakeReleases): a newer release is out, and this build is a source install.
        ["update", "check"],
        ["update"],
        // Added with the screens for people: stopping the host, then finding nothing to stop.
        ["host", "delete"],
        ["host", "delete"],
    ];

    [Fact]
    public async Task Json_and_the_brief_are_the_same_as_before_the_theme()
    {
        var exe = Environment.GetEnvironmentVariable("BSPEAK_COMPAT_EXE") is { Length: > 0 } e ? e : Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "bspeak.exe" : "bspeak");
        var home = Path.Combine(Path.GetTempPath(), $"bspeak-compat-{Guid.NewGuid():N}");
        Directory.CreateDirectory(home);
        using var releases = new FakeReleases();
        await File.WriteAllTextAsync(Path.Combine(home, "config.json"),
            $$"""{ "audio": { "enabled": false }, "updates": { "check": false, "api": "{{releases.Api}}" }, "room": { "name": "Compat", "userGapMs": 300, "shutdownWhenEmptySeconds": 0 } }""");
        var transcript = new StringBuilder();
        try
        {
            foreach (var command in Script)
            {
                var (code, stdout, stderr) = await RunAsync(exe, home, command);
                transcript.Append("$ bspeak ").AppendJoin(' ', command.Select(a => a.Contains(' ') || a.Contains('\n') ? $"\"{a.Replace("\n", "\\n")}\"" : a)).Append('\n');
                transcript.Append("exit ").Append(code).Append('\n');
                transcript.Append(Mask(stdout, home));
                if (stderr.Length > 0) transcript.Append("stderr: ").Append(Mask(stderr, home));
                transcript.Append('\n');
            }
        }
        finally
        {
            await StopHostAsync(exe, home);
            try { Directory.Delete(home, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        var fixture = Path.Combine(FixturesDir(), "machine-output.txt");
        if (Environment.GetEnvironmentVariable("BSPEAK_COMPAT_WRITE") == "1")
        {
            await File.WriteAllTextAsync(fixture, transcript.ToString());
            return;
        }
        Assert.Equal((await File.ReadAllTextAsync(fixture)).ReplaceLineEndings("\n"), transcript.ToString());
    }

    /// <summary>Masks what differs from run to run: times, process ids, ports, the profile path and the build's version.</summary>
    public static string Mask(string text, string home)
    {
        text = text.ReplaceLineEndings("\n");
        text = text.Replace(home.Replace("\\", "\\\\"), "<home>").Replace(home, "<home>");
        text = Regex.Replace(text, @"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?(Z|[+-]\d\d:\d\d)?", "<time>");
        text = Regex.Replace(text, @"""(pid|port|uptimeSeconds|[a-zA-Z]*Ms|[a-zA-Z]*Seconds|secondsAgo|[a-zA-Z]*SecondsAgo)"": -?[\d.]+", @"""$1"": <n>");
        text = Regex.Replace(text, @"""(version|current)"": ""[^""]*""", @"""$1"": ""<version>""");
        text = Regex.Replace(text, @"b-speak \d+\.\d+\.\d+\S*", "b-speak <version>"); // the brief names the build
        text = Regex.Replace(text, @"\b\d+ (seconds?|minutes?) ago\b", "<n> $1 ago");
        text = Regex.Replace(text, @"""path"": ""(?!<home>[\\/]+models)[^""]*""", @"""path"": ""<path>"""); // version names the build's folder, config get the file; model paths stay
        text = Regex.Replace(text, @"127\.0\.0\.1:\d+", "127.0.0.1:<port>"); // config get shows the fake release source
        text = Regex.Replace(text, @"""platform"": ""[^""]*""", @"""platform"": ""<platform>"""); // version, on whichever machine runs the test
        return text;
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunAsync(string exe, string home, string[] args, params (string Key, string Value)[] env)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["BSPEAK_HOME"] = home;
        psi.Environment.Remove("BSPEAK_ROOM");
        psi.Environment.Remove("BSPEAK_AS");
        psi.Environment.Remove("BSPEAK_TERMINAL");
        foreach (var (key, value) in env) psi.Environment[key] = value;
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return (p.ExitCode, await stdout, await stderr);
    }

    /// <summary>Stops the host this test started, by its pid, whatever state it is in.</summary>
    private static async Task StopHostAsync(string exe, string home)
    {
        var info = Path.Combine(home, "host.json");
        if (!File.Exists(info)) return;
        var pid = Regex.Match(await File.ReadAllTextAsync(info), @"""pid"":\s*(\d+)") is { Success: true } m ? int.Parse(m.Groups[1].Value) : 0;
        await RunAsync(exe, home, ["host", "delete"]);
        if (pid == 0) return;
        try
        {
            using var host = Process.GetProcessById(pid);
            if (!host.WaitForExit(5000)) host.Kill();
        }
        catch (ArgumentException) { } // already gone
    }

    [Fact]
    public async Task Update_with_json_at_a_terminal_prints_what_piped_update_prints()
    {
        var exe = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "bspeak.exe" : "bspeak");
        var home = Path.Combine(Path.GetTempPath(), $"bspeak-compat-{Guid.NewGuid():N}");
        Directory.CreateDirectory(home);
        using var releases = new FakeReleases();
        await File.WriteAllTextAsync(Path.Combine(home, "config.json"), $$"""{ "updates": { "check": false, "api": "{{releases.Api}}" } }""");
        try
        {
            foreach (var verb in new[] { "check", "" })
            {
                string[] args = verb == "" ? ["update"] : ["update", verb];
                var piped = await RunAsync(exe, home, args);
                // BSPEAK_TERMINAL makes both streams count as a terminal, as for a person, and --json still wins.
                var json = await RunAsync(exe, home, [.. args, "--json"], ("BSPEAK_TERMINAL", "1"));
                Assert.Equal(Mask(piped.Stdout, home), Mask(json.Stdout, home));
                Assert.Equal(piped.Code, json.Code);
                Assert.StartsWith("{", piped.Stdout);
            }
        }
        finally { try { Directory.Delete(home, recursive: true); } catch (IOException) { } }
    }

    /// <summary>
    /// setup and selftest piped print what they printed before the themed setup (Fixtures/setup-output.txt, recorded the
    /// same way as machine-output.txt), and with --json at a terminal print the same again, with the same exit codes.
    /// A profile with its one model already here and a speaking engine that cannot start, so nothing is downloaded and
    /// both end in the self-test's JSON failure.
    /// </summary>
    [Fact]
    public async Task Setup_and_selftest_print_the_same_json_as_before_the_themed_setup()
    {
        var exe = Environment.GetEnvironmentVariable("BSPEAK_COMPAT_EXE") is { Length: > 0 } e ? e : Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "bspeak.exe" : "bspeak");
        var current = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "bspeak.exe" : "bspeak");
        var home = Path.Combine(Path.GetTempPath(), $"bspeak-compat-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(home, "models"));
        await File.WriteAllTextAsync(Path.Combine(home, "models", "silero_vad.onnx"), "x");
        await File.WriteAllTextAsync(Path.Combine(home, "config.json"),
            """{ "audio": { "enabled": false }, "updates": { "check": false }, "stt": { "provider": "openai" }, "tts": { "providers": ["openai"] }, "turn": { "smartTurn": false } }""");
        var transcript = new StringBuilder();
        try
        {
            foreach (var command in new[] { new[] { "setup" }, ["selftest"], ["model", "list"] })
            {
                var piped = await RunAsync(exe, home, command);
                transcript.Append("$ bspeak ").AppendJoin(' ', command).Append('\n');
                transcript.Append("exit ").Append(piped.Code).Append('\n');
                // Paths read the same on every platform.
                transcript.Append(Mask(piped.Stdout, home).Replace("\\\\", "/")).Append('\n');
                if (command[0] == "model") continue;
                // BSPEAK_TERMINAL makes both streams count as a terminal, as for a person, and --json still wins.
                var json = await RunAsync(current, home, [.. command, "--json"], ("BSPEAK_TERMINAL", "1"));
                // At a terminal the engines' log lines go to the progress on stderr, as they always have; the JSON is the same.
                Assert.Equal(WithoutLog(Mask(piped.Stdout, home)), Mask(json.Stdout, home));
                Assert.Equal(piped.Code, json.Code);
                // And without --json a person gets the themed screen, with the same exit code.
                var person = await RunAsync(current, home, command, ("BSPEAK_TERMINAL", "1"), ("NO_COLOR", "1"));
                Assert.Equal(piped.Code, person.Code);
                Assert.Contains("The speech engines did not start", person.Stdout);
                Assert.DoesNotContain("\"ok\"", person.Stdout);
            }
        }
        finally { try { Directory.Delete(home, recursive: true); } catch (IOException) { } }

        var fixture = Path.Combine(FixturesDir(), "setup-output.txt");
        if (Environment.GetEnvironmentVariable("BSPEAK_COMPAT_WRITE") == "1")
        {
            await File.WriteAllTextAsync(fixture, transcript.ToString());
            return;
        }
        Assert.Equal((await File.ReadAllTextAsync(fixture)).ReplaceLineEndings("\n"), transcript.ToString());
    }

    /// <summary>The console logger's lines ("warn: bspeak[0] ..."), which a piped run prints among its JSON.</summary>
    private static string WithoutLog(string text) => Regex.Replace(text, @"^(dbug|info|warn|fail): .*\n", "", RegexOptions.Multiline);

    /// <summary>
    /// A stand-in for GitHub's API with one release, 9.9.9, complete for this platform. Enough for update check and
    /// for update to decide; nothing is ever downloaded, since a source install stops before that.
    /// </summary>
    private sealed class FakeReleases : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();

        public string Api { get; }

        public FakeReleases()
        {
            _listener.Start();
            Api = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _ = ServeAsync();
        }

        private async Task ServeAsync()
        {
            var platform = BSpeak.Host.Updates.Platform;
            var archive = $"bspeak-9.9.9-{platform}{(platform.StartsWith("win") ? ".zip" : ".tar.gz")}";
            var release = $$"""
                { "tag_name": "v9.9.9", "html_url": "https://github.com/BlakeHastings/b-speak/releases/tag/v9.9.9", "prerelease": false, "draft": false,
                  "body": "### Features\n\n* **cli:** something new ([#1](https://example/1))",
                  "assets": [ { "name": "{{archive}}", "browser_download_url": "{{Api}}/download/{{archive}}" },
                              { "name": "SHA256SUMS", "browser_download_url": "{{Api}}/download/SHA256SUMS" } ] }
                """;
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch (Exception) { return; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        var reader = new StreamReader(stream, Encoding.ASCII);
                        var path = (await reader.ReadLineAsync())?.Split(' ').ElementAtOrDefault(1) ?? "";
                        while (await reader.ReadLineAsync() is { Length: > 0 }) { }
                        var (status, body) = path.EndsWith("/releases/latest") || path.EndsWith("/releases/tags/v9.9.9") ? ("200 OK", release) : ("404 Not Found", """{ "message": "Not Found" }""");
                        var bytes = Encoding.UTF8.GetBytes(body);
                        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(head);
                        await stream.WriteAsync(bytes);
                    }
                });
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }

    private static string FixturesDir([System.Runtime.CompilerServices.CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "Fixtures");
}
