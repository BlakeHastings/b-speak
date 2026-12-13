using System.Threading.Channels;

namespace BSpeak.Infrastructure.Audio;

/// <summary>Mono float mic frames at <see cref="SampleRate"/>. <see cref="CaptureDevice"/> in the host; a WAV fixture in tests.</summary>
public interface ICaptureSource
{
    int SampleRate { get; }

    ChannelReader<float[]> Frames { get; }
}

/// <summary>
/// Watches the capture pipeline without changing it: one call per 32 ms window with what the endpointer made of
/// it, and one per finished transcription. Called on the capture and transcription threads, so implementations
/// must return quickly and must not modify the window.
/// </summary>
public interface ICaptureObserver
{
    /// <param name="window">The 512 samples at 16 kHz exactly as the endpointer saw them (after mute-while-playing).</param>
    void Window(float[] window, EndpointResult result);

    /// <summary>Transcripts arrive in the order the turns committed.</summary>
    void Transcribed(string text);

    /// <summary>The floor rule let an agent have the floor, right after the <see cref="Window"/> call for that window.</summary>
    void FloorReleased(FloorRelease release) { }
}
