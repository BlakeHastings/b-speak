using BSpeak.Application;

namespace BSpeak.Host;

/// <summary>
/// Runs Smart Turn off the capture thread for <see cref="BSpeak.Infrastructure.Audio.UserFloor"/> and owns the
/// detector, so the host can dispose its ONNX session when it stops. Disposing while a call is still running on the
/// thread pool is safe: the detector is disposed by whichever comes last, the stop or the last running call. A call
/// that starts after the stop fails with <see cref="ObjectDisposedException"/>, which the floor rule treats as Smart
/// Turn failing.
/// </summary>
internal sealed class SmartTurnJudge(IEndOfTurnDetector detector) : IDisposable
{
    private readonly object _gate = new();
    private int _running;
    private bool _stopped, _disposed;

    /// <summary>The judge to hand to the floor rule.</summary>
    public Task<float> Judge(float[] audio) => Task.Run(() => Evaluate(audio));

    /// <summary>Runs the detector on this thread.</summary>
    public float Evaluate(float[] audio)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            _running++;
        }
        try { return detector.CompletionProbability(audio); }
        finally
        {
            bool last;
            lock (_gate) last = --_running == 0 && _stopped;
            if (last) DisposeDetector();
        }
    }

    /// <summary>Stops taking calls and disposes the detector now, or when the call still running finishes.</summary>
    public void Dispose()
    {
        bool idle;
        lock (_gate)
        {
            _stopped = true;
            idle = _running == 0;
        }
        if (idle) DisposeDetector();
    }

    private void DisposeDetector()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        (detector as IDisposable)?.Dispose();
    }
}
