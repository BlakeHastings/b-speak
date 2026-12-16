using System.Threading.Channels;
using BSpeak.Application;
using Microsoft.Extensions.Logging;

namespace BSpeak.Infrastructure.Audio;

/// <summary>
/// The capture side: mic frames at the device rate, resampled to 16 kHz, cut into 32 ms windows, scored
/// by voice detection and segmented by the endpointer. Onset tells the room you started speaking; a
/// committed turn goes to speech to text on its own worker so capture never stalls; an abandoned turn
/// closes the turn with an empty transcript. Each onset gets a sequence number that its transcript (or its
/// abandonment) carries, so the room matches them exactly. With <see cref="AudioOptions.BargeInDuckDb"/> set
/// (the default) the onset is provisional: the room ducks an agent's playback, and stops it only when the
/// endpointer confirms the speech (it lasted <c>MinSpeechMs</c>); an abandoned onset restores it. A commit
/// confirms its onset too, in case the endpointer never said so separately. After every window the <see cref="UserFloor"/>
/// decides whether an agent may now have the floor, and the room hears it through
/// <see cref="RoomService.ReleaseUserFloor"/>. An optional <see cref="ICaptureObserver"/> sees every window,
/// result and release (session recording, turn metrics) without taking part.
/// </summary>
public sealed class CapturePipeline(
    ICaptureSource capture,
    RenderDevice render,
    IVoiceActivityDetector vad,
    ISpeechToText stt,
    RoomService room,
    AudioOptions options,
    ILogger logger,
    ICaptureObserver? observer = null,
    UserFloor? floor = null)
{
    private readonly Channel<(float[] Audio, int Seq)> _utterances = Channel.CreateUnbounded<(float[], int)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly UserFloor _floor = floor ?? new UserFloor(new FloorOptions(), options.OnsetThreshold, judge: null, "no end of turn model given", logger);
    private int _seq;
    private bool _confirmed = true;
    private int _lastShipped;

    /// <summary>The floor rule in use.</summary>
    public UserFloor Floor => _floor;

    public Task RunAsync(CancellationToken ct) => Task.WhenAll(
        Task.Run(() => CaptureLoopAsync(ct), ct),
        Task.Run(() => TranscribeLoopAsync(ct), ct));

    private async Task CaptureLoopAsync(CancellationToken ct)
    {
        var resampler = new PushResampler(capture.SampleRate, 16_000);
        var endpointer = new Endpointer(options);
        var pending = new List<float>(4096);
        var read = new float[8192];
        try
        {
            await foreach (var frame in capture.Frames.ReadAllAsync(ct))
            {
                resampler.Write(frame);
                int n;
                while ((n = resampler.Read(read)) > 0)
                    for (var i = 0; i < n; i++) pending.Add(read[i]);

                while (pending.Count >= Endpointer.WindowSamples)
                {
                    var window = pending.GetRange(0, Endpointer.WindowSamples).ToArray();
                    pending.RemoveRange(0, Endpointer.WindowSamples);
                    // Suppress by zeroing, never by dropping: the endpointer counts silence to end a turn.
                    if (options.MuteMicWhilePlaying && render.IsActive) Array.Clear(window);
                    var probability = vad.Probability(window);
                    var result = endpointer.Process(window, probability);
                    observer?.Window(window, result);
                    Handle(result);
                    if (_floor.Observe(window, probability, result, endpointer.Speaking, endpointer.SegmentWindows) is { } release)
                    {
                        logger.LogDebug("[capture] floor released ({Reason})", release.Reason);
                        room.ReleaseUserFloor(_lastShipped);
                        observer?.FloorReleased(release);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogError(ex, "[capture] capture loop stopped"); }
        finally { _utterances.Writer.TryComplete(); }
    }

    private void Handle(EndpointResult result)
    {
        switch (result.Kind)
        {
            case EndpointKind.Onset:
                logger.LogDebug("[capture] speech onset");
                _confirmed = false;
                room.SpeechOnset(++_seq, provisional: options.BargeInDuckDb is not null);
                break;
            case EndpointKind.Confirmed:
                Confirm();
                break;
            case EndpointKind.Committed:
                Confirm();
                logger.LogDebug("[capture] utterance {Seconds:F1}s", result.Audio!.Length / 16_000.0);
                _lastShipped = _seq;
                _utterances.Writer.TryWrite((result.Audio, _seq));
                break;
            case EndpointKind.Abandoned:
                logger.LogDebug("[capture] onset dropped as noise");
                room.Utterance("", _seq);
                break;
        }
    }

    /// <summary>The current onset is speech, not noise: a barge-in it began now stops the agent.</summary>
    private void Confirm()
    {
        if (_confirmed) return;
        _confirmed = true;
        logger.LogDebug("[capture] speech confirmed");
        room.SpeechConfirmed(_seq);
    }

    private async Task TranscribeLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var (audio, seq) in _utterances.Reader.ReadAllAsync(ct))
            {
                var text = "";
                var started = DateTime.UtcNow;
                try { text = await stt.TranscribeAsync(audio, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "[stt] transcription failed"); }
                logger.LogInformation("[stt] \"{Text}\" ({Ms} ms)", text, (int)(DateTime.UtcNow - started).TotalMilliseconds);
                observer?.Transcribed(text);
                room.Utterance(text, seq);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
