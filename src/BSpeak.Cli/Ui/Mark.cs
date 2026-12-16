namespace BSpeak.Cli.Ui;

/// <summary>
/// The b-speak mark: the waveform of someone saying "b-speak", two rows tall. A short burst for "b", a breath for
/// the hyphen, a long rise and fall for "speak". Each run draws it from a fresh seed, so it is never quite the
/// same twice, the way a voice never is. Shown only on the welcome and the top of the root help.
/// </summary>
public static class Mark
{
    // Loudness over the word, one value per column: "b" (a plosive: sudden, short), the hyphen's breath, then
    // "speak": the hiss of the s, the open "ea" at its loudest, and the clipped k.
    private static readonly double[] Envelope = [0.35, 0.95, 0.8, 0.4, 0.12, 0.08, 0.3, 0.45, 0.75, 1.0, 0.95, 0.85, 0.6, 0.7, 0.25, 0.1];

    public static int Width => Envelope.Length;

    /// <summary>Column heights in eighths of a cell, from 1 to 16 (two rows).</summary>
    public static int[] Heights(int seed)
    {
        var random = new Random(seed);
        return Envelope.Select(e => Math.Clamp((int)Math.Round(16 * e * (0.6 + 0.4 * random.NextDouble())), 1, 16)).ToArray();
    }

    /// <summary>The mark's two rows, colored teal to sky from left to right.</summary>
    public static Line[] Render(int seed, Caps caps)
    {
        var heights = Heights(seed);
        var top = new Line();
        var bottom = new Line();
        for (var c = 0; c < heights.Length; c++)
        {
            var style = new Style(Theme.Teal.Mix(Theme.Sky, c / (double)(heights.Length - 1)), 36);
            top.Add(caps.Glyphs.Level(heights[c] - 8), style);
            bottom.Add(caps.Glyphs.Level(heights[c]), style);
        }
        return [top, bottom];
    }

    /// <summary>
    /// A small live level meter, <paramref name="width"/> bars of one row: the speaking pulse used by spinners and by
    /// the room view while someone talks. Deterministic for a given seed and frame.
    /// </summary>
    public static string Meter(int seed, long frame, int width, Glyphs glyphs)
    {
        var chars = new char[width];
        for (var i = 0; i < width; i++)
        {
            // Two slow waves at different speeds plus a little per-bar jitter: lively, but not noise.
            var t = frame * 0.55 + i * 0.9 + (seed & 0xff) * 0.1;
            var level = 0.5 + 0.3 * Math.Sin(t) + 0.2 * Math.Sin(t * 1.7 + seed % 7);
            var jitter = Hash(seed, frame, i) % 3 - 1;
            chars[i] = glyphs.Levels[Math.Clamp((int)Math.Round(1 + level * 6) + jitter, 1, 8)];
        }
        return new string(chars);
    }

    /// <summary>A quiet line: the meter at rest.</summary>
    public static string Flat(int width, Glyphs glyphs) => new(glyphs.Levels[1], width);

    /// <summary>A stable seed for a name, so each agent's meter moves its own way.</summary>
    public static int SeedOf(string name)
    {
        var h = 17;
        foreach (var ch in name) h = unchecked(h * 31 + char.ToLowerInvariant(ch));
        return h & 0x7fffffff;
    }

    private static int Hash(int seed, long frame, int i)
    {
        unchecked
        {
            var h = (uint)seed * 2654435761u ^ (uint)frame * 2246822519u ^ (uint)i * 3266489917u;
            h ^= h >> 15;
            h *= 2246822519u;
            h ^= h >> 13;
            return (int)(h & 0x7fffffff);
        }
    }
}
