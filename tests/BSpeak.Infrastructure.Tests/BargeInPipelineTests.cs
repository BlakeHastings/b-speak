using BSpeak.Application;
using BSpeak.Domain;
using BSpeak.Infrastructure.Audio;
using Microsoft.Extensions.Logging.Abstractions;

namespace BSpeak.Infrastructure.Tests;

/// <summary>Issue #14 end to end on the capture side: a sound too short to be speech ducks the agent and lets it go on; speech stops it.</summary>
public sealed class BargeInPipelineTests
{
    private sealed class RecordingPlayback : IPlayback
    {
        private readonly List<string> _calls = [];

        public IReadOnlyList<string> Calls
        {
            get { lock (_calls) return [.. _calls]; }
        }

        private void Add(string call)
        {
            lock (_calls) _calls.Add(call);
        }

        public void Play(PlaybackRequest request) => Add($"play {request.SpeechId}");
        public void Stop(string speechId) => Add($"stop {speechId}");
        public void Duck(bool on) => Add(on ? "duck" : "unduck");
        public void PlayEarcon(Earcon earcon) => Add($"earcon {earcon}");
    }

    private static float[] Tone(double seconds) =>
        Enumerable.Range(0, (int)(seconds * 16_000)).Select(i => (float)(0.1 * Math.Sin(2 * Math.PI * 220 * i / 16_000))).ToArray();

    private static float[] Silence(double seconds) => new float[(int)(seconds * 16_000)];

    private static async Task<(RoomService Room, RecordingPlayback Playback, string SpeechId)> RunAsync(AudioOptions options, float[] audio)
    {
        var playback = new RecordingPlayback();
        var room = new RoomService(RoomSettings.Default, SpeechRules.Default, new SystemClock(), new InMemoryEventLog(), playback);
        room.Join("Atlas");
        var speech = room.PostSpeech("Atlas", "Here is the first part. Here is the second part.", replyTo: null);
        room.PlaybackStarted(speech.Id);
        using var render = new RenderDevice(options);
        var pipeline = new CapturePipeline(new FakeCaptureSource(16_000, audio, 160), render, new EnergyVad(), new CountingStt(), room, options, NullLogger.Instance);
        await pipeline.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        return (room, playback, speech.Id);
    }

    [Fact]
    public async Task A_short_sound_ducks_the_agent_and_lets_it_carry_on()
    {
        var options = new AudioOptions { DeviceSampleRate = 16_000 };
        var (room, playback, id) = await RunAsync(options, [.. Silence(1), .. Tone(0.2), .. Silence(1.5)]);

        Assert.Equal(["play s1", "duck", "unduck"], playback.Calls);
        Assert.Equal(SpeechState.Playing, room.GetSpeech(id).State);
    }

    [Fact]
    public async Task Speech_after_a_short_sound_still_stops_the_agent()
    {
        var options = new AudioOptions { DeviceSampleRate = 16_000 };
        var (room, playback, id) = await RunAsync(options, [.. Silence(1), .. Tone(0.2), .. Silence(1.5), .. Tone(1), .. Silence(1.5)]);

        Assert.Equal(["play s1", "duck", "unduck", "duck", "stop s1", "unduck"], playback.Calls);
        Assert.Equal(SpeechState.Interrupted, room.GetSpeech(id).State);
    }

    [Fact]
    public async Task Without_ducking_a_short_sound_stops_the_agent_at_the_onset()
    {
        var options = new AudioOptions { DeviceSampleRate = 16_000, BargeInDuckDb = null };
        var (room, playback, id) = await RunAsync(options, [.. Silence(1), .. Tone(0.2), .. Silence(1.5)]);

        Assert.Equal(["play s1", "stop s1"], playback.Calls);
        Assert.Equal(SpeechState.Interrupted, room.GetSpeech(id).State);
    }
}
