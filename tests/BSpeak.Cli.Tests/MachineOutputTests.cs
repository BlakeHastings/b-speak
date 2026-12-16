using System.Diagnostics;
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
    ];

    [Fact]
    public async Task Json_and_the_brief_are_the_same_as_before_the_theme()
    {
        var exe = Environment.GetEnvironmentVariable("BSPEAK_COMPAT_EXE") is { Length: > 0 } e ? e : Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "bspeak.exe" : "bspeak");
        var home = Path.Combine(Path.GetTempPath(), $"bspeak-compat-{Guid.NewGuid():N}");
        Directory.CreateDirectory(home);
        await File.WriteAllTextAsync(Path.Combine(home, "config.json"),
            """{ "audio": { "enabled": false }, "updates": { "check": false }, "room": { "userGapMs": 300, "shutdownWhenEmptySeconds": 0 } }""");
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
        text = Regex.Replace(text, @"""version"": ""[^""]*""", @"""version"": ""<version>""");
        text = Regex.Replace(text, @"b-speak \d+\.\d+\.\d+\S*", "b-speak <version>"); // the brief names the build
        text = Regex.Replace(text, @"\b\d+ (seconds?|minutes?) ago\b", "<n> $1 ago");
        return text;
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunAsync(string exe, string home, string[] args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["BSPEAK_HOME"] = home;
        psi.Environment.Remove("BSPEAK_ROOM");
        psi.Environment.Remove("BSPEAK_AS");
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

    private static string FixturesDir([System.Runtime.CompilerServices.CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "Fixtures");
}
