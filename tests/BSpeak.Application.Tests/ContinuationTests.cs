using BSpeak.Application;
using BSpeak.Domain;

namespace BSpeak.Application.Tests;

/// <summary>Continuations and the floor hold after a mic utterance, through the service, as an agent sees them.</summary>
public sealed class ContinuationTests
{
    private static string Violation(Action act) => Assert.Throws<DomainViolation>(act).Code;

    [Fact]
    public void Picking_up_after_a_second_delivers_one_thought_and_a_reply_to_the_part_is_stale()
    {
        var h = new Harness();
        var atlas = h.Room.Join("Atlas");
        h.Room.Join("Nova");

        h.Say("Atlas, look at the parser");
        h.Clock.Advance(1);
        h.Say("and also the tests.");

        var items = h.Room.Inbox("Atlas", atlas.InboxAfter).Items.Where(i => i.Kind == "utterance").ToList();
        Assert.Equal([(1, (int?)null), (2, 1)], items.Select(i => (i.UtteranceId!.Value, i.Continues)));
        var whole = items[1];
        Assert.Equal(("Atlas, look at the parser and also the tests.", "Atlas", true), (whole.Text, whole.AddressedTo, whole.ForYou));
        Assert.Equal(1, h.Room.ListUtterances("Nova", 1).Single().Continues);

        Assert.Equal("conversation-moved-on", Violation(() => h.Room.PostSpeech("Atlas", "On it.", replyTo: 1)));
        Assert.Equal(SpeechState.Queued, h.Room.PostSpeech("Atlas", "On it, parser and tests.", replyTo: 2).State);
    }

    [Fact]
    public void Picking_up_after_an_agent_started_playing_barges_in_and_starts_a_new_thought()
    {
        var h = new Harness();
        h.Room.Join("Atlas");
        h.Say("Atlas, look at the parser.");
        h.Room.PostSpeech("Atlas", "Looking now.", replyTo: 1);
        h.Clock.Advance(0.7);
        h.Room.Tick();
        h.Room.PlaybackStarted("s1");

        h.Say("Oh, and the lexer.");
        Assert.Equal(SpeechState.Interrupted, h.Room.GetSpeech("s1").State);
        var next = h.Room.ListUtterances("Atlas", 1).Single();
        Assert.Equal((2, "Oh, and the lexer.", (int?)null), (next.Id, next.Text, next.Continues));
    }

    [Fact]
    public void A_reply_queued_against_the_part_is_withdrawn_once_and_never_played()
    {
        var h = new Harness();
        h.Room.Join("Atlas");
        h.Room.PostSpeech("Atlas", "Build is green.", null);         // plays now: the floor is free
        h.PlayThrough("s1");
        h.Clock.Advance(5);

        h.Say("Atlas, look at the parser");
        var early = h.Room.PostSpeech("Atlas", "Looking at the parser.", replyTo: 1);
        h.Clock.Advance(0.5);
        h.Room.Tick();                                                // still inside the gap: not granted
        var mark = h.Log.Head;
        h.Say("and the lexer.");

        Assert.Equal(SpeechState.Withdrawn, h.Room.GetSpeech(early.Id).State);
        Assert.Equal(1, h.Log.After(mark, int.MaxValue).Count(e => e.Event is SpeechWithdrawn));
        Assert.Equal(1, h.Log.After(0, int.MaxValue).Count(e => e.Event is SpeechWithdrawn w && w.SpeechId == early.Id));
        Assert.DoesNotContain($"play {early.Id}", h.Playback.Calls);
        var withdrawn = h.Room.Inbox("Atlas", mark).Items.Single(i => i.Kind == "speech-withdrawn");
        Assert.Equal(("user-spoke", "Looking at the parser."), (withdrawn.Reason, withdrawn.Text));
    }

    [Fact]
    public void A_mic_utterance_holds_the_floor_until_capture_releases_it_and_a_typed_one_waits_the_user_gap()
    {
        var h = new Harness();
        h.Room.Join("Atlas");
        h.Room.SpeechOnset(1);
        h.Room.PostSpeech("Atlas", "Waiting for you.", null);
        h.Room.Utterance("Atlas, the thing is", 1);                   // withdraws it: posted before what you said
        h.Room.PostSpeech("Atlas", "Go on.", replyTo: 1);

        h.Clock.Advance(2);
        h.Room.Tick();
        Assert.DoesNotContain("play s2", h.Playback.Calls);           // the user gap passed long ago; capture has not released
        h.Room.ReleaseUserFloor(1);
        Assert.Contains("play s2", h.Playback.Calls);                 // granted at once
        h.PlayThrough("s2");

        h.Clock.Advance(5);
        h.Room.SpeechOnset();
        h.Room.Utterance("Atlas, that is all.");
        h.Room.PostSpeech("Atlas", "Got it.", replyTo: 2);
        h.Clock.Advance(0.7);
        h.Room.Tick();
        Assert.Contains("play s3", h.Playback.Calls);
    }

    [Fact]
    public void Without_a_release_the_floor_opens_at_the_ceiling()
    {
        var h = new Harness();
        h.Room.Join("Atlas");
        h.Room.SpeechOnset(1);
        h.Room.Utterance("Atlas, the thing is", 1);
        h.Room.PostSpeech("Atlas", "Go on.", replyTo: 1);
        h.Clock.Advance(2.9);
        h.Room.Tick();
        Assert.DoesNotContain("play s1", h.Playback.Calls);
        h.Clock.Advance(0.1);
        h.Room.Tick();
        Assert.Contains("play s1", h.Playback.Calls);
    }

    [Fact]
    public void A_hand_raised_for_the_part_stays_up_and_revisable_and_direct_replies_use_the_whole_thought()
    {
        var h = new Harness();
        h.Room.Join("Atlas");
        h.Room.Join("Nova");
        h.Room.SetTurnMode(TurnMode.HandsUp, "test");

        h.Say("Everyone, what about the schema");
        var hand = h.Room.PostSpeech("Nova", "I have a schema idea.", null);
        Assert.True(hand.HandUp);
        h.Clock.Advance(1);
        h.Say("and the migration?");

        Assert.Equal(SpeechState.Queued, h.Room.GetSpeech(hand.Id).State);
        Assert.Equal(hand.Id, Assert.Single(h.Room.Turns().Hands).SpeechId);
        Assert.True(h.Room.ReviseSpeech("Nova", hand.Id, "I have a schema and migration idea.").HandUp);

        // A direct reply to the part is stale; a direct reply to the whole thought skips the line.
        Assert.Equal("conversation-moved-on", Violation(() => h.Room.PostSpeech("Atlas", "Schema looks fine.", replyTo: 1)));
        var direct = h.Room.PostSpeech("Atlas", "Schema is fine and the migration is ready.", replyTo: 2);
        Assert.False(direct.HandUp);
        h.Clock.Advance(1);
        h.Room.Tick();
        Assert.Contains($"play {direct.Id}", h.Playback.Calls);
        Assert.DoesNotContain($"play {hand.Id}", h.Playback.Calls);
    }
}
