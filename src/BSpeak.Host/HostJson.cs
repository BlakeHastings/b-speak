using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using BSpeak.Application;
using BSpeak.Domain;
using BSpeak.Infrastructure.Audio;
using BSpeak.Infrastructure.Speech;

namespace BSpeak.Host;

/// <summary>
/// Every type the host and its files read or write as JSON, described at compile time so serialization needs no
/// reflection and survives trimming. The options (names, enums, indentation) come from whoever uses it:
/// <see cref="Profile.Json"/> for files and the CLI, the HTTP API's own options for requests and responses.
/// </summary>
/// <remarks>
/// Metadata mode only: serialization then runs the same converters, in the same order, as reflection did, so
/// the output is byte for byte what it was. A type missing here fails loudly the first time it is used (reflection
/// is off everywhere, tests included), never silently.
/// </remarks>
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
// Files in the profile
[JsonSerializable(typeof(BSpeakConfig))]
[JsonSerializable(typeof(HostInfo))]
[JsonSerializable(typeof(Preferences))]
[JsonSerializable(typeof(InstallInfo))]
[JsonSerializable(typeof(Updates.Cache))]
[JsonSerializable(typeof(StagedUpdate))]
[JsonSerializable(typeof(AutoUpdateRecord))]
[JsonSerializable(typeof(UpdateStatus))]
// GitHub's release JSON
[JsonSerializable(typeof(Release))]
// The HTTP API: requests
[JsonSerializable(typeof(JoinRequest))]
[JsonSerializable(typeof(UtteranceRequest))]
[JsonSerializable(typeof(SpeechRequest))]
[JsonSerializable(typeof(ListeningRequest))]
[JsonSerializable(typeof(HandoffRequest))]
[JsonSerializable(typeof(HandoffPatch))]
[JsonSerializable(typeof(ModeRequest))]
[JsonSerializable(typeof(SpeechPatch))]
[JsonSerializable(typeof(TurnsRequest))]
[JsonSerializable(typeof(CallOnRequest))]
[JsonSerializable(typeof(ParticipantPatch))]
[JsonSerializable(typeof(VolumeRequest))]
[JsonSerializable(typeof(HostPatch))]
// The HTTP API: responses
[JsonSerializable(typeof(HostStatus))]
[JsonSerializable(typeof(HealthResponse))]
[JsonSerializable(typeof(StoppingResponse))]
[JsonSerializable(typeof(LeftResponse))]
[JsonSerializable(typeof(VoicesResponse))]
[JsonSerializable(typeof(VolumeResponse))]
[JsonSerializable(typeof(UtterancePosted))]
[JsonSerializable(typeof(ListeningView))]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(JoinResult))]
[JsonSerializable(typeof(ParticipantView))]
[JsonSerializable(typeof(IReadOnlyList<ParticipantView>))]
[JsonSerializable(typeof(UtteranceBatch))]
[JsonSerializable(typeof(SpeechView))]
[JsonSerializable(typeof(IReadOnlyList<SpeechView>))]
[JsonSerializable(typeof(TurnsView))]
[JsonSerializable(typeof(InboxBatch))]
[JsonSerializable(typeof(HandoffView))]
[JsonSerializable(typeof(IReadOnlyList<HandoffView>))]
[JsonSerializable(typeof(IEnumerable<EventView>))]
[JsonSerializable(typeof(IReadOnlyList<AudioDevice>))]
[JsonSerializable(typeof(IReadOnlyList<ModelFile>))]
[JsonSerializable(typeof(SttBackendStatus))]
[JsonSerializable(typeof(IReadOnlyList<DiscoveredRoom>))]
// The events GET /api/events shows, each by its own type (JsonMetadataTests checks that none is missing)
[JsonSerializable(typeof(ParticipantJoined))]
[JsonSerializable(typeof(ParticipantLeft))]
[JsonSerializable(typeof(VoiceChanged))]
[JsonSerializable(typeof(ListeningPaused))]
[JsonSerializable(typeof(ListeningResumed))]
[JsonSerializable(typeof(ListeningModeChanged))]
[JsonSerializable(typeof(UserStartedSpeaking))]
[JsonSerializable(typeof(UserSpoke))]
[JsonSerializable(typeof(UtteranceDiscarded))]
[JsonSerializable(typeof(FloorGranted))]
[JsonSerializable(typeof(HandoffPosted))]
[JsonSerializable(typeof(HandoffUpdated))]
[JsonSerializable(typeof(SpeechQueued))]
[JsonSerializable(typeof(PlaybackStarted))]
[JsonSerializable(typeof(PlaybackFinished))]
[JsonSerializable(typeof(SpeechInterrupted))]
[JsonSerializable(typeof(SpeechWithdrawn))]
[JsonSerializable(typeof(TurnModeChanged))]
[JsonSerializable(typeof(HandRaised))]
[JsonSerializable(typeof(HandCalledOn))]
[JsonSerializable(typeof(HandsAsked))]
[JsonSerializable(typeof(SpeechRevised))]
internal sealed partial class HostJson : JsonSerializerContext;

public static class JsonOptionsExtensions
{
    /// <summary>The metadata these options have for <typeparamref name="T"/>; throws when no resolver of theirs knows it.</summary>
    public static JsonTypeInfo<T> Info<T>(this JsonSerializerOptions options) => (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));
}
