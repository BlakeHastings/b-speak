using System.Text.Json.Serialization;
using BSpeak.Application;

namespace BSpeak.Infrastructure.Audio;

// The lines of a session recording's JSONL file (see TurnObserver), one record per kind of line. Every line starts
// with type, sample and at; the names are written in camelCase, and a null is left out.

internal sealed record SessionHeader(string Type, long Sample, DateTimeOffset At, int Version, int SampleRate, int WindowSamples, string Wav, string Audio,
    EndpointerSettings Endpointer, HeuristicSettings Heuristics, BargeInSettings BargeIn, FloorSettings? Floor, EarlyEndSettings? EarlyEnd);

internal sealed record EndpointerSettings(float OnsetThreshold, float OffsetThreshold, int OnsetMs, int MinSpeechMs, int EndOfTurnSilenceMs,
    int PreRollMs, int MaxUtteranceSeconds, bool MuteMicWhilePlaying, int DeviceSampleRate);

internal sealed record HeuristicSettings(double CutOffWindowSeconds, double TalkedOverWindowSeconds);

internal sealed record BargeInSettings(double? DuckDb);

internal sealed record FloorSettings(string Rule, string? FallbackReason, int MinSilenceMs, float Threshold, int RecheckMs, int CapMs, string CapFrom, int FallbackGapMs);

internal sealed record EarlyEndSettings(int MinSilenceMs, float Threshold, int RecheckMs);

/// <summary>onset, confirmed and abandoned.</summary>
internal sealed record SampleEvent(string Type, long Sample, DateTimeOffset At);

internal sealed record CommittedEvent(string Type, long Sample, DateTimeOffset At, int Utterance, long StartSample, int? EarlyAfterMs);

internal sealed record CutOffEvent(string Type, long Sample, DateTimeOffset At, int Utterance, double ResumedAfterSeconds);

internal sealed record TalkedOverEvent(string Type, long Sample, DateTimeOffset At, int Utterance, double AgentStartedAfterSeconds);

internal sealed record TranscriptEvent(string Type, long Sample, DateTimeOffset At, int Utterance, string Text, long ArrivedAtSample);

internal sealed record FloorReleasedEvent(string Type, long Sample, DateTimeOffset At, string Reason, double? Probability, long CheckedAtSample);

/// <summary>playback-started and playback-finished.</summary>
internal sealed record PlaybackEvent(string Type, long Sample, DateTimeOffset At, string SpeechId, string Participant);

internal sealed record PlaybackInterruptedEvent(string Type, long Sample, DateTimeOffset At, string SpeechId, string Participant, int HeardThrough);

internal sealed record EndEvent(string Type, long Sample, DateTimeOffset At, int Commits, int BargeIns, int ProbableCutOffs, int ProbableTalkedOver,
    int NoiseBargeIns, int EarlyEnds, FloorReleaseCounts FloorReleases);

/// <summary>Compile-time metadata for the recording's lines, so writing them needs no reflection.</summary>
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(SessionHeader))]
[JsonSerializable(typeof(SampleEvent))]
[JsonSerializable(typeof(CommittedEvent))]
[JsonSerializable(typeof(CutOffEvent))]
[JsonSerializable(typeof(TalkedOverEvent))]
[JsonSerializable(typeof(TranscriptEvent))]
[JsonSerializable(typeof(FloorReleasedEvent))]
[JsonSerializable(typeof(PlaybackEvent))]
[JsonSerializable(typeof(PlaybackInterruptedEvent))]
[JsonSerializable(typeof(EndEvent))]
internal sealed partial class SessionJson : JsonSerializerContext;
