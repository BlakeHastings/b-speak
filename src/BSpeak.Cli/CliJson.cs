using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using BSpeak.Host;
using BSpeak.Infrastructure.Audio;
using BSpeak.Infrastructure.Speech;

namespace BSpeak.Cli;

// The JSON the CLI prints for agents and scripts, and the bodies it sends the host. Each record is one shape, its
// properties in the order they print (camelCase). This output is a contract: change a shape only on purpose.

internal sealed record VersionOutput(string Version, string Platform, string Method, string Path);
internal sealed record ConfigOutput(string Path, BSpeakConfig Config);
internal sealed record UpdateSkipped(bool Updated, string Current, string? Latest, string Channel, string Reason);
internal sealed record UpdateDone(bool Updated, string From, string To, string Channel, string Notes, string Next);
internal sealed record SkillInstalled(string Installed, string UpdatesWith);
internal sealed record HostNotStopped(bool Stopping, string Reason);
internal sealed record HostStopping(bool Stopping, int Pid);
internal sealed record SelfTestFailed(bool Ok, string Error, string Hint);
internal sealed record DumpOutput(string Provider, string Dir, List<DumpPiece> Pieces);
internal sealed record DumpPiece(string Text, int RawSpeechStartsMs, int RenderedSpeechStartsMs, double RawSeconds, double RenderedSeconds);

/// <summary>What selftest and setup print: the fields they always had, in the same order, then where speech to text ran and why.</summary>
internal sealed record SelfTestOutput(
    bool Ok, string Said, string Heard, string Voice, double SpeechSeconds, bool VoiceDetected, bool TurnDetected,
    long LoadMs, long FirstTtsMs, long TtsMs, long ShortTtsMs, long FirstAudioMs, long FirstSttMs, long SttMs,
    string? WhisperRuntime, string TtsProvider, IReadOnlyList<string> TtsSkipped, bool Played, SttBackendStatus? SttBackend);

// Request bodies the host's own request records do not match exactly (the CLI sends names where the host reads enums).
internal sealed record TurnsBody(string Mode, string? As);
internal sealed record TurnsModeBody(string Mode);
internal sealed record CallNextBody(string By);
internal sealed record ListeningModeBody(string Mode, string? WakeWord);
internal sealed record HandoffPatchBody(string Status, string? Note, string? By);
internal sealed record VolumeStepBody(string Step);
internal sealed record VolumeLevelBody(int? Volume);
internal sealed record NetworkPatchBody(bool Network, int? Port);

/// <summary>Compile-time metadata for everything the CLI writes or reads as JSON besides the host's types.</summary>
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(VersionOutput))]
[JsonSerializable(typeof(ConfigOutput))]
[JsonSerializable(typeof(UpdateSkipped))]
[JsonSerializable(typeof(UpdateDone))]
[JsonSerializable(typeof(SkillInstalled))]
[JsonSerializable(typeof(HostNotStopped))]
[JsonSerializable(typeof(HostStopping))]
[JsonSerializable(typeof(SelfTestFailed))]
[JsonSerializable(typeof(DumpOutput))]
[JsonSerializable(typeof(SelfTestOutput))]
[JsonSerializable(typeof(ModelChoices))]
[JsonSerializable(typeof(ModelPatched))]
[JsonSerializable(typeof(TurnsBody))]
[JsonSerializable(typeof(TurnsModeBody))]
[JsonSerializable(typeof(CallNextBody))]
[JsonSerializable(typeof(ListeningModeBody))]
[JsonSerializable(typeof(HandoffPatchBody))]
[JsonSerializable(typeof(VolumeStepBody))]
[JsonSerializable(typeof(VolumeLevelBody))]
[JsonSerializable(typeof(NetworkPatchBody))]
[JsonSerializable(typeof(ReleaseNotes.Cached))]
[JsonSerializable(typeof(Ui.UpdateNews.Seen))]
internal sealed partial class CliJson : JsonSerializerContext;
