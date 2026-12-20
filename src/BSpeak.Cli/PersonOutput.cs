using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using BSpeak.Cli.Ui;
using BSpeak.Host;
using BSpeak.Infrastructure.Audio;
using BSpeak.Infrastructure.Speech;

namespace BSpeak.Cli;

/// <summary>
/// The commands a person runs, at a terminal: each gathers what its screen needs and prints it. Only called when
/// <see cref="Screens.ForPerson"/> says so; otherwise the same commands print their JSON from <see cref="Cli"/>,
/// untouched. Exit codes are the same either way.
/// </summary>
internal static class PersonOutput
{
    /// <summary>The host's status, for <c>host get</c> and <c>host post</c>.</summary>
    public static HostScreen Host => (caps, body) => Screens.Host(caps, body, HostClient.Target?.ToString(), DateTimeOffset.Now);

    /// <summary>A host's answer: its screen when it succeeded, the error when it did not.</summary>
    public static List<Line> Answer(Caps caps, HttpStatusCode status, string body, HostScreen screen)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(body); }
        catch (JsonException) { node = null; }
        if (status == HttpStatusCode.OK && node is not null) return screen(caps, node);
        return Screens.HostError(caps, node, status == HttpStatusCode.OK ? "The host's answer could not be read." : $"The host answered {(int)status} {status}.");
    }

    public static int HostNotRunning()
    {
        Screens.Print(Screens.HostNotRunning(Term.Out));
        return ExitCodes.Ok;
    }

    public static int HostStopped(bool stopped, int? pid)
    {
        Screens.Print(Screens.HostStopped(Term.Out, stopped, pid));
        return ExitCodes.Ok;
    }

    public static int Refused(string message)
    {
        Screens.Print(Layout.Failed(Term.Out, message));
        return ExitCodes.Rule;
    }

    public static int Rooms(IReadOnlyList<DiscoveredRoom> rooms, int seconds, int discoveryPort)
    {
        Screens.Print(Screens.Rooms(Term.Out, rooms, seconds, discoveryPort));
        return ExitCodes.Ok;
    }

    public static int Version()
    {
        var updates = TryLoadConfig()?.Updates ?? new UpdateOptions();
        var current = Updates.CurrentVersion;
        var staged = Updates.ReadStaged() is { } s && Updates.IsNewer(s.Version, current) ? s.Version : null;
        Screens.Print(Screens.Version(Term.Out, current, updates.Channel, updates.Auto, Updates.InstallMethod, Updates.Platform, AppContext.BaseDirectory, staged));
        return ExitCodes.Ok;
    }

    public static int Config()
    {
        BSpeakConfig config;
        try { config = Profile.LoadConfig(); }
        catch (JsonException ex)
        {
            // Without a screen this is an unhandled exception; a person gets the reason and what to do.
            Screens.Print(Screens.ConfigBroken(Term.Out, Profile.ConfigPath, ex.Message));
            return ExitCodes.Usage;
        }
        var changed = Screens.Changed(JsonSerializer.SerializeToNode(config, Profile.Json.Info<BSpeakConfig>()), JsonSerializer.SerializeToNode(new BSpeakConfig(), Profile.Json.Info<BSpeakConfig>()));
        Screens.Print(Screens.Config(Term.Out, Path.GetFullPath(Profile.ConfigPath), changed));
        return ExitCodes.Ok;
    }

    public static int Devices()
    {
        var audio = TryLoadConfig()?.Audio ?? new AudioOptions();
        var devices = PortAudioSystem.List();
        int? Pick(string setting, bool output)
        {
            try
            {
                var index = PortAudioSystem.Resolve(setting, output);
                return devices.Any(d => d.Index == index && (output ? d.OutputChannels : d.InputChannels) > 0) ? index : null;
            }
            catch (InvalidOperationException) { return null; }
        }
        var list = devices.Select(d => new Screens.Device(d.Index, d.Name, d.InputChannels > 0, d.OutputChannels > 0, d.IsDefaultInput, d.IsDefaultOutput)).ToList();
        Screens.Print(Screens.Devices(Term.Out, list, audio.Enabled, audio.InputDevice, Pick(audio.InputDevice, false), audio.OutputDevice, Pick(audio.OutputDevice, true)));
        return ExitCodes.Ok;
    }

    public static int Models(IReadOnlyList<ModelFile> files, SttBackendStatus? backend)
    {
        Screens.Print(Screens.Models(Term.Out, files.Select(f => new Screens.ModelFileInfo(f.Name, f.Present, f.Bytes)).ToList(), Path.GetFullPath(Profile.ModelsDir), backend));
        return ExitCodes.Ok;
    }

    public static int Skill(string dir, bool claude)
    {
        string installed;
        try { installed = Updates.InstallSkill(dir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Screens.Print(Screens.SkillFailed(Term.Out, ex.Message));
            return ExitCodes.Rule;
        }
        Screens.Print(Screens.SkillInstalled(Term.Out, installed, claude));
        return ExitCodes.Ok;
    }

    private static BSpeakConfig? TryLoadConfig()
    {
        try { return Profile.LoadConfig(); }
        catch (JsonException) { return null; }
    }
}
