using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using BSpeak.Infrastructure.Audio;
using BSpeak.Infrastructure.Speech;

namespace BSpeak.TurnEval;

/// <summary>
/// Imports meetings from the AMI Meeting Corpus (CC BY 4.0, https://groups.inf.ed.ac.uk/ami/corpus/) into the neutral
/// format: one recording per participant, the audio of their own headset microphone, their manually transcribed
/// words with forced-aligned times, sentence ends from the transcript punctuation, dialogue-act ends, and everyone
/// else's talk spurts. Downloads into a cache outside the repository.
/// </summary>
public sealed partial class AmiImporter(string cacheDir, string corpusDir, HttpClient http, TextWriter log)
{
    public const string AnnotationsUrl = "https://groups.inf.ed.ac.uk/ami/AMICorpusAnnotations/ami_public_manual_1.6.2.zip";
    public const string AudioUrl = "https://groups.inf.ed.ac.uk/ami/AMICorpusMirror/amicorpus/{0}/audio/{0}.Headset-{1}.wav";
    public const string License = "AMI Meeting Corpus, CC BY 4.0 (https://groups.inf.ed.ac.uk/ami/corpus/license.shtml)";

    /// <summary>Another speaker's words closer together than this form one talk spurt.</summary>
    public const double SpurtJoinSeconds = 0.5;

    public static readonly string[] DefaultMeetings = ["ES2002b", "IS1009b", "TS3003b"];

    private string AnnotationsZip => Path.Combine(cacheDir, "ami_public_manual_1.6.2.zip");

    public async Task ImportAsync(IEnumerable<string> meetings, CancellationToken ct = default)
    {
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(corpusDir);
        await DownloadAsync(AnnotationsUrl, AnnotationsZip, ct);
        using var zip = ZipFile.OpenRead(AnnotationsZip);
        var channels = ReadChannels(Entry(zip, "corpusResources/meetings.xml"));

        foreach (var meeting in meetings)
        {
            if (!channels.TryGetValue(meeting, out var agents)) throw new ArgumentException($"{meeting} is not in the AMI meetings list.");
            var words = agents.Keys.ToDictionary(a => a, a => ReadWords(zip, meeting, a));
            foreach (var (agent, channel) in agents.OrderBy(kv => kv.Key))
            {
                var id = $"ami-{meeting}.{agent}";
                var wav = Path.Combine(corpusDir, id + ".wav");
                await DownloadAsync(string.Format(CultureInfo.InvariantCulture, AudioUrl, meeting, channel), wav, ct);
                EnsureSixteenKilohertzMono(wav);
                var others = agents.Keys.Where(a => a != agent).SelectMany(a => Spurts(words[a], a)).OrderBy(s => s.Start).ToList();
                var recording = new EvalRecording(id, $"AMI {meeting}, participant {agent}, Headset-{channel}", License, id + ".wav",
                    words[agent].Select(w => w.Word).ToList(), others);
                Corpus.Save(recording, corpusDir);
                log.WriteLine($"[ami] {id}: {recording.Words.Count} words, {others.Count} spurts by others");
            }
        }
    }

    private static string Entry(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"{name} is not in the AMI annotations.");
        using var reader = new StreamReader(entry.Open(), Encoding.Latin1);
        return reader.ReadToEnd();
    }

    /// <summary>Meeting to (participant letter to headset channel), from corpusResources/meetings.xml.</summary>
    public static Dictionary<string, Dictionary<string, int>> ReadChannels(string meetingsXml)
    {
        var doc = XDocument.Parse(meetingsXml);
        return doc.Descendants().Where(e => e.Name.LocalName == "meeting")
            .ToDictionary(
                m => (string)m.Attribute("observation")!,
                m => m.Elements().Where(e => e.Name.LocalName == "speaker")
                    .ToDictionary(s => (string)s.Attribute("nxt_agent")!, s => int.Parse((string)s.Attribute("channel")!, CultureInfo.InvariantCulture)));
    }

    /// <summary>A parsed AMI word: the neutral word plus the AMI id it came from.</summary>
    public sealed record AmiWord(string Id, EvalWord Word);

    private static List<AmiWord> ReadWords(ZipArchive zip, string meeting, string agent)
    {
        var words = Entry(zip, $"words/{meeting}.{agent}.words.xml");
        var actsName = $"dialogueActs/{meeting}.{agent}.dialog-act.xml";
        var acts = zip.GetEntry(actsName) is null ? null : Entry(zip, actsName);
        return ParseWords(words, acts);
    }

    /// <summary>
    /// Parses an AMI words file. Punctuation is a separate token (<c>punc="true"</c>): '.', '?' and '!' mark the word
    /// before it as a sentence end. Words without times, vocal sounds, disfluency markers and gaps are skipped. When a
    /// dialogue-act file is given, the last timed word of every act is marked as an act end.
    /// </summary>
    public static List<AmiWord> ParseWords(string wordsXml, string? actsXml)
    {
        var doc = XDocument.Parse(wordsXml);
        XNamespace nite = "http://nite.sourceforge.net/";
        var tokens = doc.Root!.Elements().ToList();
        var order = new Dictionary<string, int>();
        for (var i = 0; i < tokens.Count; i++)
            if ((string?)tokens[i].Attribute(nite + "id") is { } tid) order[tid] = i;

        // Token index of each kept word, and the parsed word.
        var kept = new List<(int Token, string Id, double Start, double End, string Text)>();
        var sentenceEnd = new HashSet<int>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Name.LocalName != "w") continue;
            if ((string?)t.Attribute("punc") == "true")
            {
                if (t.Value is "." or "?" or "!" && kept.Count > 0) sentenceEnd.Add(kept.Count - 1);
                continue;
            }
            if (!TryTime(t, "starttime", out var start) || !TryTime(t, "endtime", out var end)) continue;
            kept.Add((i, (string)t.Attribute(nite + "id")!, start, end, t.Value));
        }

        var actEnd = new HashSet<int>();
        if (actsXml is not null)
        {
            var tokenToKept = new Dictionary<int, int>();
            for (var k = 0; k < kept.Count; k++) tokenToKept[kept[k].Token] = k;
            foreach (var href in XDocument.Parse(actsXml).Descendants().Where(e => e.Name.LocalName == "dact")
                         .SelectMany(d => d.Elements().Where(e => e.Name.LocalName == "child"))
                         .Select(c => (string?)c.Attribute("href")).OfType<string>())
            {
                var m = ActRange().Match(href);
                if (!m.Success || !order.TryGetValue(m.Groups[1].Value, out var from)) continue;
                var to = m.Groups[2].Success && order.TryGetValue(m.Groups[2].Value, out var last) ? last : from;
                for (var i = to; i >= from; i--)
                    if (tokenToKept.TryGetValue(i, out var k)) { actEnd.Add(k); break; }
            }
        }

        return kept.Select((w, k) => new AmiWord(w.Id, new EvalWord(
            Math.Round(w.Start, 3), Math.Round(w.End, 3), w.Text,
            SentenceEnd: sentenceEnd.Contains(k),
            ActEnd: actsXml is null ? null : actEnd.Contains(k)))).ToList();
    }

    private static bool TryTime(XElement e, string name, out double value)
    {
        value = 0;
        return (string?)e.Attribute(name) is { } s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    [GeneratedRegex(@"#id\(([^)]+)\)(?:\.\.id\(([^)]+)\))?")]
    private static partial Regex ActRange();

    /// <summary>Joins one speaker's words into talk spurts: words less than <see cref="SpurtJoinSeconds"/> apart.</summary>
    public static IEnumerable<EvalSpurt> Spurts(IEnumerable<AmiWord> words, string speaker)
    {
        EvalSpurt? current = null;
        foreach (var w in words.Select(x => x.Word).OrderBy(w => w.Start))
        {
            if (current is not null && w.Start - current.End < SpurtJoinSeconds)
                current = current with { End = Math.Max(current.End, w.End), Text = current.Text + " " + w.Text };
            else
            {
                if (current is not null) yield return current;
                current = new EvalSpurt(w.Start, w.End, speaker, w.Text);
            }
        }
        if (current is not null) yield return current;
    }

    private async Task DownloadAsync(string url, string path, CancellationToken ct)
    {
        if (File.Exists(path) && new FileInfo(path).Length > 0) return;
        log.WriteLine($"[ami] downloading {url}");
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using (var src = await response.Content.ReadAsStreamAsync(ct))
        await using (var dst = File.Create(path + ".part"))
            await src.CopyToAsync(dst, ct);
        File.Move(path + ".part", path, overwrite: true);
    }

    /// <summary>AMI headset audio is documented as 16 kHz mono 16-bit; check it, and convert in place if it is not.</summary>
    private void EnsureSixteenKilohertzMono(string wav)
    {
        var info = WavInfo.Read(wav);
        if (info is { SampleRate: 16_000, Channels: 1 }) return;
        log.WriteLine($"[ami] {Path.GetFileName(wav)} is {info.SampleRate} Hz x{info.Channels}; converting to 16 kHz mono");
        var (samples, rate) = WavAudio.Decode(File.ReadAllBytes(wav));
        File.WriteAllBytes(wav, WavAudio.EncodePcm16(Resampling.Resample(samples, rate, 16_000), 16_000));
    }
}

/// <summary>The format fields of a WAV header.</summary>
public readonly record struct WavInfo(int SampleRate, int Channels, int Bits)
{
    public static WavInfo Read(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "RIFF") throw new InvalidDataException($"{path} is not a WAV file.");
        reader.ReadBytes(8);
        while (reader.BaseStream.Position + 8 <= reader.BaseStream.Length)
        {
            var id = Encoding.ASCII.GetString(reader.ReadBytes(4));
            var size = reader.ReadInt32();
            if (id == "fmt ")
            {
                reader.ReadInt16();
                var channels = reader.ReadInt16();
                var rate = reader.ReadInt32();
                reader.ReadBytes(6);
                var bits = reader.ReadInt16();
                return new WavInfo(rate, channels, bits);
            }
            reader.BaseStream.Seek(size + (size & 1), SeekOrigin.Current);
        }
        throw new InvalidDataException($"{path} has no fmt chunk.");
    }
}
