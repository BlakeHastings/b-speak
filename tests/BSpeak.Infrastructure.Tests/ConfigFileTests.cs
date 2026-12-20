using System.Text.Json;
using BSpeak.Host;

namespace BSpeak.Infrastructure.Tests;

/// <summary>Changing one setting leaves the rest of config.json exactly as it was typed.</summary>
public sealed class ConfigFileTests
{
    private static string Set(string text, string name, string json) => ConfigFile.Set(text, name.Split('.'), json);

    [Fact]
    public void Replaces_a_value_and_nothing_else()
    {
        const string text = """
            // mine
            {
              "stt": { "model": "small.en", /* why: accents */ "language": "en", }, // trailing comma kept
              "tts": { "providers": [ "phonon", "kokoro" ] },
            }
            """;
        Assert.Equal(text.Replace("\"small.en\"", "\"base.en\""), Set(text, "stt.model", "\"base.en\""));
        Assert.Equal(text.Replace("[ \"phonon\", \"kokoro\" ]", "[\"kokoro\"]"), Set(text, "tts.providers", "[\"kokoro\"]"));
    }

    [Theory]
    [InlineData("{}", """{ "stt": { "backend": "cpu" } }""")]
    [InlineData("""{ "stt": {} }""", """{ "stt": { "backend": "cpu" } }""")]
    [InlineData("""{ "stt": { "model": "x" } }""", """{ "stt": { "backend": "cpu", "model": "x" } }""")]
    [InlineData("""{"stt":{"model":"x"}}""", """{"stt":{ "backend": "cpu", "model":"x"}}""")]
    [InlineData("""{ "stt": null }""", """{ "stt": { "backend": "cpu" } }""")]
    [InlineData("""{ "STT": { "Backend": "auto" } }""", """{ "STT": { "Backend": "cpu" } }""")] // names match whatever their case
    [InlineData("""{ "stt": { "backend": "a", "backend": "b" } }""", """{ "stt": { "backend": "a", "backend": "cpu" } }""")] // the one that counts
    [InlineData("""{ "turn": { "backend": "no" } }""", """{ "stt": { "backend": "cpu" }, "turn": { "backend": "no" } }""")]
    [InlineData("{\n    \"turn\": {}\n}", "{\n    \"stt\": { \"backend\": \"cpu\" },\n    \"turn\": {}\n}")] // indented as its neighbors
    [InlineData("{\r\n\t\"turn\": {}\r\n}", "{\r\n\t\"stt\": { \"backend\": \"cpu\" },\r\n\t\"turn\": {}\r\n}")]
    [InlineData("{ // mïne\n  \"turn\": {}\n}", "{ // mïne\n  \"stt\": { \"backend\": \"cpu\" },\n  \"turn\": {}\n}")] // a comment stays on its line
    [InlineData("{\n  \"stt\": {\n    \"model\": \"x\"\n  }\n}", "{\n  \"stt\": {\n    \"backend\": \"cpu\",\n    \"model\": \"x\"\n  }\n}")]
    public void Adds_what_is_not_there(string before, string after) => Assert.Equal(after, Set(before, "stt.backend", "\"cpu\""));

    [Fact]
    public void The_starter_file_keeps_all_its_comments()
    {
        var text = Profile.StarterConfig;
        foreach (var (name, json) in new[] { ("stt.model", "\"base.en\""), ("stt.backend", "\"cpu\""), ("tts.providers", "[\"kokoro\"]") }) text = Set(text, name, json);
        Assert.All(Profile.StarterConfig.Split('\n').Where(l => l.Contains("//")), line => Assert.Contains(line.TrimEnd('\r'), text));
        using var parsed = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        Assert.Equal("base.en", parsed.RootElement.GetProperty("stt").GetProperty("model").GetString());
        Assert.Equal("cpu", parsed.RootElement.GetProperty("stt").GetProperty("backend").GetString());
        Assert.Equal("kokoro", parsed.RootElement.GetProperty("tts").GetProperty("providers")[0].GetString());
    }

    [Theory]
    [InlineData("{ \"stt\": ")]
    [InlineData("[]")]
    [InlineData("")]
    public void Refuses_a_file_it_cannot_read(string text) => Assert.ThrowsAny<JsonException>(() => Set(text, "stt.model", "\"x\""));
}
