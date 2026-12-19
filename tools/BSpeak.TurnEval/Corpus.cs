using System.Text.Json;
using System.Text.Json.Serialization;

namespace BSpeak.TurnEval;

/// <summary>
/// One word the wearer said, in seconds from the start of the recording.
/// <see cref="SentenceEnd"/> and <see cref="ActEnd"/> mark where a complete thought ends. A source that has no
/// dialogue acts can leave <see cref="ActEnd"/> out; when <see cref="SentenceEnd"/> is left out it is read from the
/// text (a word ending in '.', '?' or '!').
/// </summary>
public sealed record EvalWord(double Start, double End, string Text, bool? SentenceEnd = null, bool? ActEnd = null)
{
    [JsonIgnore]
    public bool EndsUnit => EndsSentence || (ActEnd ?? false);

    [JsonIgnore]
    public bool EndsSentence => SentenceEnd ?? EndsWithTerminalPunctuation(Text);

    [JsonIgnore]
    public double Mid => (Start + End) / 2;

    private static bool EndsWithTerminalPunctuation(string text)
    {
        var t = text.TrimEnd();
        return t.Length > 0 && t[^1] is '.' or '?' or '!';
    }
}

/// <summary>A stretch of speech by someone other than the wearer (a talk spurt), in seconds.</summary>
public sealed record EvalSpurt(double Start, double End, string Speaker, string? Text = null)
{
    [JsonIgnore]
    public double Duration => End - Start;
}

/// <summary>
/// The neutral on-disk format: <c>&lt;id&gt;.json</c> next to <c>&lt;id&gt;.wav</c> (16 kHz mono). The words are the
/// wearer's (whoever wears the microphone the WAV came from); <see cref="Others"/> are when anyone else spoke, so the
/// scorer knows when the floor really passed. Any source (AMI, a recording of the owner talking to agents) only
/// has to write this pair.
/// </summary>
public sealed record EvalRecording(
    string Id,
    string Source,
    string? License,
    string Audio,
    IReadOnlyList<EvalWord> Words,
    IReadOnlyList<EvalSpurt> Others)
{
    /// <summary>
    /// How this recording's words are cut into true turns. Left out (AMI), the default meeting rule applies; a
    /// session recording sets <see cref="TurnRules.OneHuman"/>, because its only other speakers are agents.
    /// </summary>
    public TurnRules? Turns { get; init; }

    /// <summary>For a session recording: what the live host counted and the settings it ran with.</summary>
    public LiveSession? Live { get; init; }

    /// <summary>The folder the JSON was loaded from, so <see cref="Audio"/> can be resolved.</summary>
    [JsonIgnore]
    public string Directory { get; init; } = "";

    [JsonIgnore]
    public string AudioPath => Path.IsPathRooted(Audio) ? Audio : Path.Combine(Directory, Audio);
}

/// <summary>
/// The live host's own view of a recorded session, from its JSONL: the counts in the <c>end</c> event (null when
/// the host died before writing one) and every endpointer setting in force, so a replay can be compared like for like.
/// </summary>
public sealed record LiveSession(
    int? Commits,
    int? BargeIns,
    int? ProbableCutOffs,
    int? ProbableTalkedOver,
    IReadOnlyDictionary<string, double> Endpointer,
    bool MuteMicWhilePlaying)
{
    /// <summary>
    /// The live utterances (an <c>onset</c> up to its <c>committed</c> or <c>abandoned</c>) in which Whisper wrote no
    /// word: candidate fillers, since Whisper drops "um" and "uh". Found at import; empty for an import made before
    /// this existed.
    /// </summary>
    public IReadOnlyList<UnwordedSpan> Unworded { get; init; } = [];

    /// <summary>
    /// True when the recording had no <c>end</c> event and the counts were taken from the events themselves
    /// (<see cref="SessionImporter.CountsFromEvents"/>).
    /// </summary>
    public bool CountedFromEvents { get; init; }

    /// <summary>Commits the live host made before the whole end-of-turn silence (<c>earlyAfterMs</c> on the event); null when the recording is from a host that never did.</summary>
    public int? EarlyEnds { get; init; }
}

/// <summary>
/// A stretch the live endpointer heard as speech but Whisper wrote no word in, in seconds: from the onset less
/// <c>onsetMs</c> to the commit less <c>endOfTurnSilenceMs</c> (where the voice probably began and ended).
/// <see cref="Committed"/> is false when the endpointer abandoned it as too short to be speech.
/// </summary>
public sealed record UnwordedSpan(double Start, double End, bool Committed);

public static class Corpus
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bspeak", "eval");

    public static void Save(EvalRecording recording, string directory)
    {
        System.IO.Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, recording.Id + ".json"), JsonSerializer.Serialize(recording, Json));
    }

    public static EvalRecording Load(string jsonPath)
    {
        var r = JsonSerializer.Deserialize<EvalRecording>(File.ReadAllText(jsonPath), Json)
            ?? throw new InvalidDataException($"{jsonPath} is empty.");
        return r with
        {
            Words = r.Words.OrderBy(w => w.Start).ToList(),
            Others = r.Others.OrderBy(o => o.Start).ToList(),
            Directory = Path.GetDirectoryName(Path.GetFullPath(jsonPath))!,
        };
    }

    /// <summary>Every recording in a folder (recursively), in a stable order.</summary>
    public static IReadOnlyList<EvalRecording> LoadAll(string directory) =>
        System.IO.Directory.EnumerateFiles(directory, "*.json", SearchOption.AllDirectories)
            .Where(p => !Path.GetFileName(Path.GetDirectoryName(p)!).StartsWith('.'))
            .Order(StringComparer.Ordinal)
            .Select(Load)
            .ToList();
}
