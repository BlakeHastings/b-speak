using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace BSpeak.Infrastructure.Speech;

/// <summary>The body of an OpenAI-compatible <c>POST /audio/speech</c>.</summary>
internal sealed record OpenAiSpeechRequest(string Model, string Input, string Voice, [property: JsonPropertyName("response_format")] string ResponseFormat, float Speed);

/// <summary>Compile-time metadata for the JSON this project writes, so it needs no reflection.</summary>
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(OpenAiSpeechRequest))]
internal sealed partial class SpeechJson : JsonSerializerContext;

/// <summary>Options for <see cref="SpeechJson"/>, kept outside it: a static there could run before the generated <c>Default</c> exists.</summary>
internal static class SpeechJsonOptions
{
    /// <summary>The web defaults (camelCase names), as <see cref="System.Net.Http.Json.JsonContent"/> uses without options.</summary>
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { TypeInfoResolver = SpeechJson.Default };

    public static JsonTypeInfo<T> Info<T>() => (JsonTypeInfo<T>)Web.GetTypeInfo(typeof(T));
}
