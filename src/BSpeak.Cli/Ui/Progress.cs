using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;

namespace BSpeak.Cli.Ui;

/// <summary>
/// Progress for the long waits a person sits through (model downloads, selftest, update, the host starting):
/// a speaking pulse and a waveform bar on stderr, and a tick for each step done.
/// Only when both stdout and stderr are a terminal, so a person is watching. Otherwise every call is a no-op
/// and the command prints exactly what it always did.
/// </summary>
public sealed class Progress : IDisposable
{
    private static Progress? _current;

    private readonly object _gate = new();
    private readonly Caps _caps;
    private readonly TextWriter _err;
    private readonly TextWriter _out;
    private readonly Timer _timer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private string? _label;
    private string? _detail;
    private long _bytes;
    private long? _total;
    private TimeSpan _stepStarted;
    private int _drawn;
    private bool _paused;
    private long _frame;

    private Progress(Caps caps, TextWriter err)
    {
        _caps = caps;
        _err = err;
        _out = Console.Out;
        Console.SetOut(new Guard(_out, this));
        _timer = new Timer(_ => Draw(), null, 0, 90);
    }

    /// <summary>A person is at a terminal: both streams are, so progress on stderr cannot end up in captured output.</summary>
    public static bool Interactive => Term.Err.Live && Term.Out.Live;

    /// <summary>Starts showing progress if a person is watching. Dispose to stop.</summary>
    public static IDisposable Begin()
    {
        if (_current is not null || !Interactive) return Nothing.Instance;
        return _current = new Progress(Term.Err, Console.Error);
    }

    /// <summary>For tests: a session drawing to <paramref name="err"/> as if a person were watching.</summary>
    internal static IDisposable BeginFor(Caps caps, TextWriter err) => _current = new Progress(caps, err);

    /// <summary>Finishes the step in progress with a tick, and starts a new one.</summary>
    public static void Step(string label) => _current?.StartStep(label);

    /// <summary>Extra words after the step, such as what the engine is doing.</summary>
    public static void Detail(string text) => _current?.Set(p => p._detail = text);

    /// <summary>How far a download is. Shows a bar when the total is known.</summary>
    public static void Bytes(long done, long? total) => _current?.Set(p => { p._bytes = done; p._total = total; });

    /// <summary>Ticks off the step in progress, optionally under a different label.</summary>
    public static void Done(string? label = null, string? note = null) => _current?.Finish(label, note, ok: true);

    /// <summary>Marks the step in progress as failed.</summary>
    public static void Failed(string? label = null, string? note = null) => _current?.Finish(label, note, ok: false);

    /// <summary>A line that stays: a warning from the engines.</summary>
    public static void Warn(string text) => _current?.Print(text);

    /// <summary>
    /// Loggers for code that reports through ILogger (the model store, the engines, the updater). While a person is
    /// watching they feed this progress; otherwise they are the plain console logger the command always used.
    /// Disposing the factory ends the progress it started.
    /// </summary>
    public static ILoggerFactory Loggers()
    {
        if (!Interactive) return LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true));
        var session = Begin();
        return new SessionFactory(LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(new Provider())), session);
    }

    // ---- rendering: pure, so tests and previews can draw any moment ----

    /// <summary>The line for a step in progress.</summary>
    /// <param name="perSecond">The download speed in bytes a second, shown after the sizes when given.</param>
    public static Line Frame(Caps caps, string label, string? detail, long bytes, long? total, long frame, double? perSecond = null, int barWidth = 24)
    {
        var g = caps.Glyphs;
        var line = new Line(new Seg(Mark.Meter(Mark.SeedOf(label), frame, 4, g), Theme.Accent), new Seg(" "), new Seg(label));
        if (total is > 0 and var t)
        {
            var fraction = Math.Clamp(bytes / (double)t, 0, 1);
            line.Add("  ").Add(Bar(caps, label, fraction, barWidth)).Add($"  {fraction * 100,3:0}%", Theme.Text).Add($"  {Size(bytes)} of {Size(t)}", Theme.Muted);
            if (perSecond is > 0 and var rate) line.Add($"  {Speed(rate)}", Theme.Muted);
        }
        else if (bytes > 0)
        {
            line.Add($"  {Size(bytes)}", Theme.Muted);
            if (perSecond is > 0 and var rate) line.Add($"  {Speed(rate)}", Theme.Muted);
        }
        else if (detail is not null) line.Add($"  {detail}", Theme.Muted);
        return line;
    }

    /// <summary>A finished step: a tick (or a cross), its label and a note such as the time it took.</summary>
    public static Line Finished(Caps caps, string label, string? note, bool ok) =>
        new(new Seg(ok ? caps.Glyphs.Ok : caps.Glyphs.Fail, ok ? Theme.Ok : Theme.Fail), new Seg(" "), new Seg(label), new Seg(note is null ? "" : $"  {note}", Theme.Muted));

    /// <summary>
    /// A download bar drawn as a waveform filling a silent track: the part done is a sound in teal, the rest a
    /// flat line. The shape is seeded by the label, so it stays put while it grows.
    /// </summary>
    public static Line Bar(Caps caps, string label, double fraction, int width)
    {
        var g = caps.Glyphs;
        var filled = (int)Math.Round(width * fraction);
        var random = new Random(Mark.SeedOf(label));
        var wave = new StringBuilder();
        for (var i = 0; i < width; i++)
        {
            var level = 3 + (int)Math.Round(4 * Math.Abs(Math.Sin(i * 0.7)) + random.Next(0, 2));
            if (i < filled) wave.Append(caps.Unicode ? g.Level(level) : "#");
        }
        return new Line(new Seg(wave.ToString(), Theme.Accent), new Seg(new string(caps.Unicode ? g.Levels[1] : '-', width - filled), Theme.Muted));
    }

    /// <summary>A download speed: "12.4 MB/s", "640 KB/s".</summary>
    public static string Speed(double bytesPerSecond) =>
        bytesPerSecond >= 1 << 20 ? $"{bytesPerSecond / (1 << 20):0.0} MB/s" : $"{Math.Max(1, bytesPerSecond / 1024):0} KB/s";

    public static string Size(long bytes) => bytes >= 1 << 30 ? $"{bytes / (double)(1 << 30):0.0} GB" : bytes >= 1 << 20 ? $"{bytes >> 20} MB" : $"{Math.Max(1, bytes >> 10)} KB";

    private static string Took(TimeSpan t) => t.TotalSeconds < 10 ? $"{t.TotalSeconds:0.0}s" : t.TotalMinutes < 1 ? $"{t.TotalSeconds:0}s" : $"{(int)t.TotalMinutes}m{t.Seconds:00}s";

    // ---- the live session ----

    private void Set(Action<Progress> change)
    {
        lock (_gate) change(this);
    }

    private void StartStep(string label)
    {
        lock (_gate)
        {
            if (_label is not null) FinishLocked(null, null, ok: true);
            _label = label;
            _detail = null;
            _bytes = 0;
            _total = null;
            _stepStarted = _clock.Elapsed;
            _paused = false;
        }
        Draw();
    }

    private void Finish(string? label, string? note, bool ok)
    {
        lock (_gate) FinishLocked(label, note, ok);
    }

    private void FinishLocked(string? label, string? note, bool ok)
    {
        if (_label is null) return;
        var took = Took(_clock.Elapsed - _stepStarted);
        var size = _total is > 0 and var t ? Size(t) : _bytes > 0 ? Size(_bytes) : null;
        PrintLocked(Finished(_caps, label ?? _label, note ?? (size is null ? took : $"{size}  {took}"), ok));
        _label = null;
    }

    private void Print(string warning)
    {
        lock (_gate) PrintLocked(new Line(new Seg($"{_caps.Glyphs.Warn} ", Theme.Warn), new Seg(warning, Theme.Warn)));
    }

    private void PrintLocked(Line line)
    {
        ClearLocked();
        _err.WriteLine(Ansi.Render(line, _caps));
        _err.Flush();
    }

    private void ClearLocked()
    {
        if (_drawn == 0) return;
        _err.Write(_caps.Color ? "\r\x1b[K" : "\r" + new string(' ', _drawn) + "\r");
        _drawn = 0;
    }

    private void Draw()
    {
        lock (_gate)
        {
            if (_label is null || _paused) return;
            var width = Math.Max(20, Term.WindowWidth - 1);
            var seconds = (_clock.Elapsed - _stepStarted).TotalSeconds;
            double? rate = _bytes > 0 && seconds > 0.5 ? _bytes / seconds : null;
            var line = Frame(_caps, _label, _detail, _bytes, _total, _frame, rate);
            // When the line does not fit, the bar gets shorter first, then the speed goes.
            if (line.Width > width) line = Frame(_caps, _label, _detail, _bytes, _total, _frame, rate, barWidth: 12);
            if (line.Width > width) line = Frame(_caps, _label, _detail, _bytes, _total, _frame, barWidth: 12);
            _frame++;
            line = line.Fit(width, _caps.Glyphs);
            var text = Ansi.Render(line, _caps);
            if (_caps.Color) _err.Write("\r" + text + "\x1b[K");
            else _err.Write("\r" + text.PadRight(_drawn));
            _drawn = line.Width;
            _err.Flush();
        }
    }

    /// <summary>Something is about to go to stdout: take the live line away first, until the next step.</summary>
    private void Pause()
    {
        lock (_gate)
        {
            _paused = true;
            ClearLocked();
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        lock (_gate)
        {
            ClearLocked();
            _label = null;
        }
        Console.SetOut(_out);
        _current = null;
    }

    /// <summary>Clears the live line before anything is written to stdout, so the two never mix.</summary>
    private sealed class Guard(TextWriter inner, Progress progress) : TextWriter
    {
        public override Encoding Encoding => inner.Encoding;
        public override void Write(char value) { progress.Pause(); inner.Write(value); }
        public override void Write(string? value) { progress.Pause(); inner.Write(value); }
        public override void Write(char[] buffer, int index, int count) { progress.Pause(); inner.Write(buffer, index, count); }
        public override void WriteLine(string? value) { progress.Pause(); inner.WriteLine(value); }
        public override void Flush() => inner.Flush();
    }

    private sealed class Nothing : IDisposable
    {
        public static readonly Nothing Instance = new();
        public void Dispose() { }
    }

    private sealed class SessionFactory(ILoggerFactory inner, IDisposable session) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => inner.CreateLogger(categoryName);
        public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);
        public void Dispose()
        {
            inner.Dispose();
            session.Dispose();
        }
    }

    /// <summary>Turns log messages into progress: downloads become steps with a bar, warnings stay on screen.</summary>
    private sealed class Provider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new ToProgress();
        public void Dispose() { }

        private sealed class ToProgress : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var values = state as IReadOnlyList<KeyValuePair<string, object?>> ?? [];
                object? Value(string key) => values.FirstOrDefault(v => v.Key == key).Value;
                var format = Value("{OriginalFormat}") as string ?? "";
                var message = formatter(state, exception);

                if (format.StartsWith("[models] downloading")) Step($"Downloading {Value("What")}");
                else if (format.EndsWith("{What} ready")) Done(Value("What")?.ToString());
                else if (Value("Bytes") is long bytes) Bytes(bytes, Value("Total") as long?);
                else if (logLevel >= LogLevel.Warning) Warn(Strip(message));
                else if (logLevel == LogLevel.Information) Detail(Strip(message));
            }

            // "[models] Whisper base: 50 MB" reads as "Whisper base: 50 MB".
            private static string Strip(string message) =>
                message.StartsWith('[') && message.IndexOf("] ", StringComparison.Ordinal) is > 0 and var end ? message[(end + 2)..] : message;
        }
    }
}
