using BSpeak.Application;
using BSpeak.Domain;

namespace BSpeak.Application.Tests;

/// <summary>The host stops itself once the last agent has left and the room has stayed empty for the grace period.</summary>
public sealed class ShutdownTests
{
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(10);

    /// <summary>Ticks once after moving the clock on, as the host does every 100 ms.</summary>
    private static bool TickAfter(Harness h, double seconds)
    {
        h.Clock.Advance(seconds);
        h.Room.Tick();
        return h.Room.ShouldShutDown;
    }

    [Fact]
    public void An_empty_room_stops_after_the_grace_period()
    {
        var h = new Harness(shutdownWhenEmpty: Grace);
        h.Room.Join("Atlas");
        Assert.False(TickAfter(h, 60));

        h.Room.Leave("Atlas");
        Assert.False(TickAfter(h, 0));
        Assert.False(TickAfter(h, 9.9));
        Assert.True(TickAfter(h, 0.1));
    }

    [Fact]
    public void Rejoining_within_the_grace_period_keeps_the_host_alive()
    {
        var h = new Harness(shutdownWhenEmpty: Grace);
        h.Room.Join("Atlas");
        h.Room.Leave("Atlas");
        Assert.False(TickAfter(h, 0));
        Assert.False(TickAfter(h, 5));

        h.Room.Join("Atlas");
        Assert.False(TickAfter(h, 0));
        Assert.False(TickAfter(h, 600));

        // Leaving again starts the grace period over from the new leave.
        h.Room.Leave("Atlas");
        Assert.False(TickAfter(h, 0));
        Assert.False(TickAfter(h, 9));
        Assert.True(TickAfter(h, 1));
    }

    [Fact]
    public void A_room_nobody_has_joined_never_stops()
    {
        var h = new Harness(shutdownWhenEmpty: Grace);
        Assert.False(TickAfter(h, 0));
        Assert.False(TickAfter(h, 3600));
    }

    [Fact]
    public void Turned_off_it_never_stops()
    {
        var h = new Harness(shutdownWhenEmpty: null);
        h.Room.Join("Atlas");
        h.Room.Leave("Atlas");
        Assert.False(TickAfter(h, 0));
        Assert.False(TickAfter(h, 3600));
    }

    [Fact]
    public void Idle_expiry_emptying_the_room_also_stops_it()
    {
        var h = new Harness(shutdownWhenEmpty: Grace);
        h.Room.Join("Atlas");
        Assert.False(TickAfter(h, RoomSettings.Default.IdleTimeout.TotalSeconds + 1));
        Assert.Empty(h.Room.Status().Participants);
        Assert.Contains(h.Log.After(0, int.MaxValue), e => e.Event is ParticipantLeft { Reason: LeaveReason.TimedOut });

        Assert.False(TickAfter(h, 9));
        Assert.True(TickAfter(h, 1));
    }

    [Fact]
    public void A_goodbye_that_has_the_floor_plays_out_before_the_grace_period_starts()
    {
        var h = new Harness(shutdownWhenEmpty: Grace);
        h.Room.Join("Atlas");
        var bye = h.Room.PostSpeech("Atlas", "Goodbye for now. Everything is committed.", replyTo: null);
        Assert.Equal("play s1", h.Playback.Calls.Last());

        // The agent leaves before playback even starts. Its goodbye keeps the floor.
        h.Room.Leave("Atlas");
        Assert.Equal(SpeechState.Queued, h.Room.GetSpeech(bye.Id).State);
        Assert.DoesNotContain("stop s1", h.Playback.Calls);
        Assert.False(TickAfter(h, 0));
        Assert.False(TickAfter(h, 60));
        // Leaving does not forget the voice the goodbye was granted with; only the end of the speech does.
        Assert.Equal(1, h.Room.GrantedVoiceCount);

        h.PlayThrough(bye.Id);
        Assert.Equal(SpeechState.Finished, h.Room.GetSpeech(bye.Id).State);
        var started = h.Log.After(0, int.MaxValue).Select(e => e.Event).OfType<PlaybackStarted>().Single();
        Assert.Equal(h.Playback.Played.Single().Voice, started.Voice);
        Assert.Equal(0, h.Room.GrantedVoiceCount);

        Assert.False(TickAfter(h, 0));
        Assert.False(TickAfter(h, 9));
        Assert.True(TickAfter(h, 1));
    }

    [Fact]
    public void Speech_still_waiting_in_line_is_withdrawn_when_its_agent_leaves()
    {
        var h = new Harness(shutdownWhenEmpty: Grace);
        h.Room.Join("Atlas");
        h.Room.Join("Nova");
        var novas = h.Room.PostSpeech("Nova", "The build is green.", replyTo: null);
        var atlas = h.Room.PostSpeech("Atlas", "Goodbye.", replyTo: null);

        h.Room.Leave("Atlas");
        Assert.Equal(SpeechState.Withdrawn, h.Room.GetSpeech(atlas.Id).State);
        Assert.Equal(new FloorSlot(novas.Id, "Nova"), h.Room.Status().Floor);
    }

    [Fact]
    public void An_idle_agent_loses_even_the_speech_that_has_the_floor()
    {
        var h = new Harness(shutdownWhenEmpty: Grace);
        h.Room.Join("Atlas");
        var s = h.Room.PostSpeech("Atlas", "Still there?", replyTo: null);
        h.Clock.Advance(RoomSettings.Default.IdleTimeout.TotalSeconds + 1);
        h.Room.Tick();
        Assert.Equal(SpeechState.Withdrawn, h.Room.GetSpeech(s.Id).State);
        Assert.Contains("stop s1", h.Playback.Calls);
    }

    [Fact]
    public void A_room_announcement_still_playing_delays_the_stop()
    {
        var h = new Harness(shutdownWhenEmpty: Grace);
        h.Room.Join("Atlas");
        h.Say("Hands up.");
        var announcement = h.Playback.Played.Last().SpeechId;
        Assert.StartsWith("room", announcement);

        h.Room.Leave("Atlas");
        Assert.False(TickAfter(h, 0));
        Assert.False(TickAfter(h, 60));

        h.Room.PlaybackDrained(announcement);
        Assert.False(TickAfter(h, 0));
        Assert.False(TickAfter(h, 9));
        Assert.True(TickAfter(h, 1));
    }
}
