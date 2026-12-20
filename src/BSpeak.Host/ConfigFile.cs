using System.Text;
using System.Text.Json;

namespace BSpeak.Host;

/// <summary>
/// Changes one setting in config.json and nothing else: comments, order, spacing and every other setting stay as they
/// were typed. (Writing the parsed config back would lose the comments and pin every default.)
/// </summary>
public static class ConfigFile
{
    private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Sets <paramref name="name"/> ("stt.model") in this profile's config.json, writing the starter file first if there is none.</summary>
    /// <param name="json">The new value, as JSON.</param>
    public static void Set(string name, string json)
    {
        Profile.LoadConfig(); // writes the starter file on first run, and refuses a file that does not parse
        var bytes = File.ReadAllBytes(Profile.ConfigPath);
        var bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        var text = Encoding.UTF8.GetString(bom ? bytes.AsSpan(3) : bytes);
        File.WriteAllText(Profile.ConfigPath, Set(text, name.Split('.'), json), new UTF8Encoding(bom));
    }

    /// <summary><paramref name="text"/> with the setting at <paramref name="path"/> set to <paramref name="json"/>.</summary>
    internal static string Set(string text, IReadOnlyList<string> path, string json)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        var (start, length, insertion) = Locate(utf8, path, json);
        var changed = Encoding.UTF8.GetString([.. utf8.AsSpan(0, start), .. Encoding.UTF8.GetBytes(insertion), .. utf8.AsSpan(start + length)]);
        // Never write a file b-speak could not read back.
        using var check = JsonDocument.Parse(changed, Lenient);
        return changed;
    }

    /// <summary>Which bytes to replace with what: the setting's value, or nothing at the top of the innermost object that exists.</summary>
    private static (int Start, int Length, string Text) Locate(byte[] utf8, IReadOnlyList<string> path, string json)
    {
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new JsonException("config.json does not hold a JSON object.");
        var objectStart = (int)reader.TokenStartIndex;
        for (var level = 0; ; level++)
        {
            // Names match whatever their case, as reading the config does; when one is there twice, the last wins.
            (int Start, int End, bool IsObject)? found = null;
            var empty = true;
            var scan = reader;
            while (scan.Read() && scan.TokenType == JsonTokenType.PropertyName)
            {
                empty = false;
                var match = string.Equals(scan.GetString(), path[level], StringComparison.OrdinalIgnoreCase);
                scan.Read();
                var at = scan;
                scan.Skip();
                if (!match) continue;
                found = ((int)at.TokenStartIndex, (int)scan.BytesConsumed, at.TokenType == JsonTokenType.StartObject);
                reader = at;
            }
            var last = level == path.Count - 1;
            if (found is { } value && (last || !value.IsObject)) return (value.Start, value.End - value.Start, last ? json : Nest(path, level + 1, json));
            if (found is null) return Insert(utf8, objectStart, empty, level, $"\"{path[level]}\": {(last ? json : Nest(path, level + 1, json))}");
            objectStart = found.Value.Start;
        }
    }

    private static string Nest(IReadOnlyList<string> path, int from, string json) =>
        from == path.Count ? json : $"{{ \"{path[from]}\": {Nest(path, from + 1, json)} }}";

    /// <summary>
    /// At the top of the object, where no comment or trailing comma can be in the way: on a line of its own when the
    /// object is spread over lines, else beside its neighbors.
    /// </summary>
    private static (int, int, string) Insert(byte[] utf8, int objectStart, bool empty, int level, string property)
    {
        var after = Encoding.UTF8.GetString(utf8.AsSpan(objectStart + 1));
        var rest = after.TrimStart(' ', '\t');
        var comma = empty ? "" : ",";
        if (rest.Length == 0 || (rest[0] is not ('\r' or '\n') && !rest.StartsWith("//")))
            return (objectStart + 1, 0, $" {property}{comma}{(after.Length > 0 && after[0] is ' ' or '\t' ? "" : " ")}");
        // The end of the brace's line, after any comment on it.
        var lineEnd = after.IndexOfAny(['\r', '\n']);
        if (lineEnd < 0) lineEnd = after.Length;
        var newline = after.Contains("\r\n") ? "\r\n" : "\n";
        // Indented as the next line is, when that is inside this object.
        var next = after[lineEnd..].TrimStart('\r', '\n');
        var indent = next[..^next.TrimStart(' ', '\t').Length];
        if (empty || indent.Length == 0) indent = new string(' ', 2 * (level + 1));
        return (objectStart + 1 + Encoding.UTF8.GetByteCount(after.AsSpan(0, lineEnd)), 0, $"{newline}{indent}{property}{comma}");
    }
}
