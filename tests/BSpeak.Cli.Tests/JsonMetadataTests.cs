using System.Text.Json;
using BSpeak.Domain;
using BSpeak.Host;

namespace BSpeak.Cli.Tests;

/// <summary>
/// b-speak serializes without reflection (it is off in these tests too), so every type it writes needs
/// source-generated metadata. The events are written by their runtime type, which no compiler checks: a new event
/// missing from <see cref="HostJson"/> would break GET /api/events, so this finds it first.
/// </summary>
public sealed class JsonMetadataTests
{
    [Fact]
    public void Reflection_based_json_is_off()
    {
        Assert.False(JsonSerializer.IsReflectionEnabledByDefault);
        Assert.Throws<InvalidOperationException>(() => JsonSerializer.Serialize(new { a = 1 }));
    }

    [Fact]
    public void Every_domain_event_has_metadata()
    {
        var events = typeof(DomainEvent).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(DomainEvent)) && !t.IsAbstract).ToList();
        Assert.NotEmpty(events);
        foreach (var type in events)
        {
            var info = Profile.Json.GetTypeInfo(type); // throws NotSupportedException when HostJson lacks it
            Assert.Equal(type, info.Type);
        }
    }

    [Fact]
    public void An_event_prints_its_own_fields_then_stream_and_type()
    {
        DomainEvent e = new ParticipantJoined("Atlas", "Miles");
        var json = JsonSerializer.SerializeToElement(e, Profile.Json.GetTypeInfo(e.GetType())).GetRawText();
        Assert.Equal("""{"name":"Atlas","voice":"Miles","stream":"room","type":"ParticipantJoined"}""", json.Replace(" ", "").Replace("\r", "").Replace("\n", ""));
    }
}
