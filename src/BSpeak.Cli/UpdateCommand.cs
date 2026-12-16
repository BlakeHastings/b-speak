using System.Diagnostics;
using BSpeak.Cli.Ui;
using BSpeak.Host;
using Microsoft.Extensions.Logging.Abstractions;

namespace BSpeak.Cli;

/// <summary>
/// <c>bspeak update</c> and <c>bspeak update check</c> for a person at a terminal: the versions and channel, what
/// changed, the steps as they happen, and a plain ending. Piped or with --json the commands keep their JSON
/// (<c>Cli.UpdateJsonAsync</c>), so agents see no change.
/// </summary>
/// <remarks>
/// This runs from the build being replaced, and the folder it runs from is swapped under it. Everything drawn after the
/// swap is drawn once before it (<see cref="Warm"/>), so nothing new has to load from the swapped folder.
/// Every outside effect is a seam, so tests and <c>--demo</c> run the same flow against fakes.
/// </remarks>
public sealed class UpdateCommand
{
    public required Caps Caps { get; init; }
    public required Func<Task<UpdateStatus>> Check { get; init; }
    public required Func<UpdateStatus, Task<ReleaseNotes?>> FetchNotes { get; init; }

    /// <summary>Who is in this machine's room, or null when the host is not running.</summary>
    public required Func<Task<IReadOnlyList<string>?>> Agents { get; init; }

    /// <summary>Downloads, verifies and installs, reporting progress, and calls the given stop-the-host step in between. Returns the version installed.</summary>
    public required Func<IProgress<UpdateProgress>, Func<Task>, Task<string>> Apply { get; init; }

    public required Func<Task> StopHost { get; init; }

    /// <summary>The version installed now, read from the install folder.</summary>
    public required Func<string?> Installed { get; init; }

    public Func<string?> ReadAnswer { get; init; } = Console.ReadLine;
    public bool EchoAnswer { get; init; } = Console.IsInputRedirected;
    public string Repo { get; init; } = new UpdateOptions().Repo;
    public string ConfigPath { get; init; } = Profile.ConfigPath;
    public bool Windows { get; init; } = OperatingSystem.IsWindows();

    /// <summary>Where the screens go. Console.Out by default, looked up at each write, since progress wraps it.</summary>
    public TextWriter? Output { get; init; }

    private TextWriter Out => Output ?? Console.Out;

    /// <summary>A person is at a terminal and did not ask for JSON: show the themed screens.</summary>
    public static bool ForPerson(Args args) => Progress.Interactive && !args.Has("json");

    /// <summary>Whether to ask before stopping the host: only with agents in the room, and never with --yes.</summary>
    public static bool ShouldAsk(IReadOnlyList<string>? agents, bool yes) => !yes && agents is { Count: > 0 };

    /// <summary>The real thing, for this machine's install.</summary>
    public static UpdateCommand ForThisMachine()
    {
        var config = Profile.LoadConfig();
        return new UpdateCommand
        {
            Caps = Term.Out,
            Repo = config.Updates.Repo,
            Check = () => Updates.CheckAsync(config.Updates, force: true),
            FetchNotes = status => ReleaseNotes.FetchAsync(config.Updates, status),
            Agents = async () => await RoomSummary.FetchAsync() is { Running: true } room ? room.Agents ?? [] : null,
            Apply = async (progress, stop) => (await Updates.ApplyAsync(config.Updates, NullLogger.Instance, stop, default, progress)).Version,
            StopHost = Cli.StopHostQuietlyAsync,
            Installed = () => Updates.InstalledVersion(AppContext.BaseDirectory) ?? Updates.CurrentVersion,
        };
    }

    public async Task<int> CheckAsync()
    {
        UpdateStatus status;
        ReleaseNotes? notes = null;
        using (Progress.Begin())
        {
            Progress.Step("Checking for a newer release");
            status = await Check();
            if (status.Available)
            {
                Progress.Detail("reading what changed");
                notes = await FetchNotes(status);
            }
        }
        Print(status.Available ? UpdateScreen.Available(Caps, status, notes) : UpdateScreen.UpToDate(Caps, status));
        return ExitCodes.Ok;
    }

    public async Task<int> RunAsync(bool yes)
    {
        UpdateStatus status;
        ReleaseNotes? notes = null;
        using (Progress.Begin())
        {
            Progress.Step("Checking for a newer release");
            status = await Check();
            if (status.Available && status.Method != "source")
            {
                Progress.Detail("reading what changed");
                notes = await FetchNotes(status);
            }
        }

        if (status.Method == "source")
        {
            Print(UpdateScreen.SourceInstall(Caps, status, Repo, ConfigPath, Windows));
            return ExitCodes.Rule;
        }
        if (!status.Available)
        {
            Print(UpdateScreen.UpToDate(Caps, status));
            return ExitCodes.Ok;
        }

        var from = status.Current;
        Print(UpdateScreen.Header(Caps, "Updating b-speak", from, status.Latest!, status.Channel));
        Print([new Line()]);
        var what = UpdateScreen.Notes(Caps, notes, status.ReleaseUrl);
        if (what.Count > 0) Print([.. what, new Line()]);

        var agents = await Agents();
        if (ShouldAsk(agents, yes))
        {
            if (!Ask(agents!))
            {
                Print([new Line(), .. UpdateScreen.Declined(Caps, from)]);
                return ExitCodes.Rule;
            }
            Print([new Line()]);
        }
        var agreed = agents ?? [];

        var steps = new Steps(this);
        string? version = null;
        Exception? failure = null;
        using (Progress.Begin())
        {
            Progress.Step("Downloading");
            Progress.Detail("finding the release");
            try
            {
                version = await Apply(steps, async () =>
                {
                    var now = await Agents();
                    var newcomers = (now ?? []).Except(agreed, StringComparer.OrdinalIgnoreCase).ToList();
                    if (!yes && newcomers.Count > 0 && !Ask(now!)) throw new DeclinedException();
                    steps.Phase = Phase.Stop;
                    // With automatic updates on, the host may swap the new build in as it exits: draw everything first.
                    Warm(from);
                    Progress.Step("Stopping the host");
                    await StopHost();
                    steps.Dropped = now;
                    steps.HostStopped = now is not null;
                    Progress.Done(UpdateScreen.Pad(now is null ? "Host not running" : "Stopped the host"),
                        now is null ? "nothing to stop" : now.Count == 0 ? "nobody was in the room" : $"{UpdateScreen.NamesText(now)} {(now.Count == 1 ? "was" : "were")} in the room");
                });
                steps.Finish(version);
            }
            catch (DeclinedException) { failure = new DeclinedException(); }
            catch (Exception ex)
            {
                failure = ex;
                Progress.Failed(UpdateScreen.Pad(steps.FailedLabel), "");
            }
        }

        if (failure is DeclinedException)
        {
            Print([new Line(), .. UpdateScreen.Declined(Caps, from)]);
            return ExitCodes.Rule;
        }
        if (failure is not null)
        {
            Print([new Line(), .. UpdateScreen.Failed(Caps, steps.Headline(status.Latest!), failure.Message, from, Installed(), steps.HostStopped)]);
            return ExitCodes.HostUnavailable;
        }
        Print([new Line(), .. UpdateScreen.Done(Caps, version!, steps.Dropped, steps.AlreadyInstalled && !steps.HostStopped)]);
        return ExitCodes.Ok;
    }

    /// <summary>Asks before stopping the host with agents in it. Only "y" or "yes" goes ahead; no answer is no.</summary>
    private bool Ask(IReadOnlyList<string> agents)
    {
        var lines = UpdateScreen.Question(Caps, agents);
        for (var i = 0; i < lines.Count - 1; i++) Out.WriteLine(Ansi.Render(lines[i], Caps).TrimEnd());
        Out.Write(Ansi.Render(lines[^1], Caps));
        Out.Flush();
        var answer = ReadAnswer()?.Trim().ToLowerInvariant();
        // A terminal echoes what was typed; an answer piped in is shown, so the screen reads the same.
        if (answer is null || EchoAnswer) Out.WriteLine(answer);
        return answer is "y" or "yes";
    }

    /// <summary>
    /// Draws every ending once, to nowhere, before the host stops (it may swap the files as it exits): the code that draws them is then loaded from
    /// this build, and nothing has to be read from the folder after the new build replaces it.
    /// </summary>
    private void Warm(string from)
    {
        var lines = new List<Line>();
        lines.AddRange(UpdateScreen.Done(Caps, from, ["Atlas"], alreadyInstalled: true));
        lines.AddRange(UpdateScreen.Failed(Caps, "warm", "warm", from, from, hostStopped: true));
        lines.AddRange(UpdateScreen.Declined(Caps, from));
        _ = Ansi.Render(lines, Caps);
        _ = Progress.Finished(Caps, "warm", "warm", ok: false);
        _ = new DeclinedException().Message;
    }

    private void Print(IEnumerable<Line> lines)
    {
        foreach (var line in lines) Out.WriteLine(Ansi.Render(line, Caps).TrimEnd());
        Out.Flush();
    }

    private sealed class DeclinedException() : Exception("Not updated: agents are in the room.");

    private enum Phase { Download, Verify, Unpack, Stop, Install }

    /// <summary>Turns the updater's reports into progress steps, and remembers what the ending needs to say.</summary>
    private sealed class Steps(UpdateCommand owner) : IProgress<UpdateProgress>
    {
        public Phase Phase = Phase.Download;
        public IReadOnlyList<string>? Dropped;
        public bool HostStopped;
        public bool AlreadyInstalled;
        private int _removed;
        private int? _skills;
        private string? _skillError;

        public void Report(UpdateProgress p)
        {
            switch (p.Stage)
            {
                case UpdateStage.Downloading:
                    Progress.Bytes(p.Bytes, p.Total);
                    break;
                case UpdateStage.Verifying:
                    Progress.Done(UpdateScreen.Pad("Downloaded"));
                    Phase = Phase.Verify;
                    Progress.Step("Checking the checksum");
                    break;
                case UpdateStage.Verified:
                    Progress.Done(UpdateScreen.Pad("Checksum verified"), $"sha256 {p.Detail?[..Math.Min(12, p.Detail.Length)]}");
                    Phase = Phase.Unpack;
                    Progress.Step("Unpacking");
                    break;
                case UpdateStage.Unpacked:
                    Progress.Done(UpdateScreen.Pad("Unpacked"), $"{p.Count} files");
                    break;
                case UpdateStage.Reused:
                    Progress.Done(UpdateScreen.Pad("Already downloaded"), "and verified, in the background");
                    break;
                case UpdateStage.Installing:
                    Phase = Phase.Install;
                    Progress.Step($"Installing {p.Detail}");
                    break;
                case UpdateStage.AlreadyInstalled:
                    AlreadyInstalled = true;
                    break;
                case UpdateStage.FilesRemoved:
                    _removed = p.Count;
                    break;
                case UpdateStage.SkillRefreshed:
                    _skills = p.Count;
                    break;
                case UpdateStage.SkillFailed:
                    _skillError = p.Detail;
                    break;
            }
        }

        /// <summary>After the swap: the last three ticks, in the order a person thinks of them.</summary>
        public void Finish(string version)
        {
            if (AlreadyInstalled)
            {
                // With automatic updates on, a host asked to stop swaps in the build this command just verified, as
                // it exits; it also refreshes the skill and clears out old files. Otherwise another update won.
                Progress.Step("Installing");
                Progress.Done(UpdateScreen.Pad(HostStopped ? $"Installed {version}" : "Already installed"),
                    HostStopped ? "swapped in by the host as it stopped" : "another update got there first");
                if (HostStopped)
                {
                    var dirs = InstallInfo.Load().SkillDirs.Count;
                    Progress.Step("Refreshing the skill");
                    Progress.Done(UpdateScreen.Pad("Skill refreshed"), dirs == 0 ? "no skill installed to refresh" : dirs == 1 ? "1 folder" : $"{dirs} folders");
                }
                return;
            }
            Progress.Done(UpdateScreen.Pad($"Installed {version}"));
            Progress.Step("Refreshing the skill");
            if (_skillError is not null) Progress.Failed(UpdateScreen.Pad("Skill not refreshed"), _skillError);
            else Progress.Done(UpdateScreen.Pad("Skill refreshed"), _skills is 0 or null ? "no skill installed to refresh" : _skills == 1 ? "1 folder" : $"{_skills} folders");
            Progress.Step("Cleaning up");
            Progress.Done(UpdateScreen.Pad(_removed > 0 ? "Cleaned up old files" : "Cleaned up"), _removed switch
            {
                0 => "no old files left behind",
                1 => "1 file the new build no longer has",
                _ => $"{_removed} files the new build no longer has",
            });
        }

        public string FailedLabel => Phase switch
        {
            Phase.Download => "Download failed",
            Phase.Verify => "Checksum did not match",
            Phase.Unpack => "Could not unpack",
            Phase.Stop => "Could not stop the host",
            _ => "Install failed",
        };

        public string Headline(string version) => Phase switch
        {
            Phase.Download => $"The download of b-speak {version} failed.",
            Phase.Verify => "The download did not match its checksum, so nothing was installed.",
            Phase.Unpack => $"The download of b-speak {version} could not be unpacked.",
            Phase.Stop => "The host did not stop, so nothing was installed.",
            _ => $"Installing b-speak {version} failed, and the old files were put back.",
        };
    }

    // ---- the demo: the same flow, against a fake release, touching nothing ----

    /// <summary>
    /// <c>bspeak update --demo</c>: a scripted update of about twelve seconds, from a fake release with fake notes and
    /// a simulated download. Nothing is downloaded, stopped or installed. <c>--fail</c> fails the checksum instead.
    /// </summary>
    public static Task<int> DemoAsync(bool fail, bool yes) => Demo(Term.Out, fail, yes, Progress.Interactive).RunAsync(yes);

    /// <summary>The demo's fake release.</summary>
    public static readonly UpdateStatus DemoStatus = new("0.4.0", "0.5.0", true, "https://github.com/BlakeHastings/b-speak/releases/tag/v0.5.0", DateTimeOffset.UtcNow, "release")
    {
        Channel = UpdateChannel.Stable,
        Auto = true,
    };

    public static readonly ReleaseNotes DemoNotes = new(
    [
        new("Features",
        [
            "cli: a themed update with release notes, progress and a demo (#19)",
            "room: agents on other machines find the room by name (#18)",
            "cli: a b-speak theme, readable help and a demo room (#17)",
        ]),
        new("Bug Fixes",
        [
            "audio: a sound too short to be speech no longer stops an agent (#16)",
            "update: keep the old build when the checksum fails (#21)",
            "tui: the transcript no longer jumps when someone joins (#22)",
        ]),
    ], "https://github.com/BlakeHastings/b-speak/releases/tag/v0.5.0");

    public const string DemoChecksumError = "bspeak-0.5.0-win-x64.zip failed its checksum (expected 3f2a9c81d0b4..., got 9c41e7a2b8f0...).";

    public static UpdateCommand Demo(Caps caps, bool fail, bool yes, bool paced)
    {
        async Task Wait(double seconds) { if (paced) await Task.Delay(TimeSpan.FromSeconds(seconds)); }
        var installed = DemoStatus.Current;
        return new UpdateCommand
        {
            Caps = caps,
            Check = async () => { await Wait(0.9); return DemoStatus; },
            FetchNotes = async _ => { await Wait(0.5); return DemoNotes; },
            Agents = () => Task.FromResult<IReadOnlyList<string>?>(["Atlas", "Nova"]),
            ReadAnswer = () =>
            {
                // A person thinks, then types y.
                if (paced) Thread.Sleep(1200);
                return "y";
            },
            EchoAnswer = true,
            StopHost = () => Wait(1.1),
            Installed = () => installed,
            Apply = async (progress, stop) =>
            {
                await Wait(0.4);
                const long total = 112L << 20;
                var clock = Stopwatch.StartNew();
                progress.Report(new UpdateProgress(UpdateStage.Downloading, 0, total));
                for (var done = 0L; done < total;)
                {
                    await Wait(0.09);
                    // About five seconds, a little uneven, like a real download.
                    done = paced ? Math.Min(total, (long)(total * Math.Pow(clock.Elapsed.TotalSeconds / 5.0, 1.08))) : total;
                    progress.Report(new UpdateProgress(UpdateStage.Downloading, done, total));
                }
                progress.Report(new UpdateProgress(UpdateStage.Verifying));
                await Wait(0.7);
                if (fail) throw new InvalidDataException(DemoChecksumError);
                progress.Report(new UpdateProgress(UpdateStage.Verified, Detail: "3f2a9c81d0b4e6f1a7c2"));
                await Wait(0.8);
                progress.Report(new UpdateProgress(UpdateStage.Unpacked, Count: 214));
                await stop();
                progress.Report(new UpdateProgress(UpdateStage.Installing, Detail: DemoStatus.Latest));
                await Wait(0.9);
                progress.Report(new UpdateProgress(UpdateStage.FilesRemoved, Count: 3));
                progress.Report(new UpdateProgress(UpdateStage.SkillRefreshed, Count: 1));
                await Wait(0.3);
                return DemoStatus.Latest!;
            },
        };
    }
}
