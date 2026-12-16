using BSpeak.Application;
using BSpeak.Domain;

namespace BSpeak.Application.Tests;

/// <summary>
/// Issue #14: a mic onset is provisional until it has lasted long enough to be speech. Playback is ducked meanwhile;
/// a confirmation stops it as a barge-in always did, and an onset dropped as noise brings it back with nothing
/// interrupted and nothing reported to the agent.
/// </summary>
public sealed class BargeInTests
{
    private static (Harness H, string SpeechId, long Before) Playing(string text = "Here is the first part. Here is the second part.")
    {
        var h = new Harness();
        h.Room.Join("Atlas");
        var s = h.Room.PostSpeech("Atlas", text, replyTo: null);
        h.Room.PlaybackStarted(s.Id);
        h.Room.SentencePlayed(s.Id, 0);
        return (h, s.Id, h.Log.Head);
    }

    [Fact]
    public void A_dropped_onset_ducks_the_speech_and_then_restores_it()
    {
        var (h, id, before) = Playing();

        h.Room.SpeechOnset(1, provisional: true);
        Assert.Equal(SpeechState.Playing, h.Room.GetSpeech(id).State);
        Assert.Equal(["play s1", "duck"], h.Playback.Calls);

        h.Clock.Advance(0.8);
        h.Room.Utterance("", 1);                                           // dropped as too short to be speech

        Assert.Equal(["play s1", "duck", "unduck"], h.Playback.Calls);     // never stopped
        Assert.Equal(SpeechState.Playing, h.Room.GetSpeech(id).State);
        Assert.Equal(id, h.Room.Status().Floor?.SpeechId);
        Assert.DoesNotContain(h.EventTypesSince(before), t => t is "SpeechInterrupted" or "SpeechWithdrawn");

        // The speech plays on to its end, and the agent hears it finished.
        h.Room.SentencePlayed(id, 1);
        h.Room.PlaybackDrained(id);
        var done = h.Room.GetSpeech(id);
        Assert.Equal(SpeechState.Finished, done.State);
        Assert.Equal(1, done.HeardThrough);
    }

    [Fact]
    public void The_inbox_does_not_report_an_interruption_that_was_undone()
    {
        var (h, id, _) = Playing();
        var after = h.Log.Head;

        h.Room.SpeechOnset(1, provisional: true);
        h.Clock.Advance(0.8);
        h.Room.Utterance("", 1);
        h.Room.SentencePlayed(id, 1);
        h.Room.PlaybackDrained(id);

        var inbox = h.Room.Inbox("Atlas", after);
        Assert.DoesNotContain(inbox.Items, i => i.Kind is "speech-interrupted" or "speech-withdrawn");
    }

    [Fact]
    public void A_confirmed_onset_stops_the_speech_and_the_agent_is_told()
    {
        var (h, id, before) = Playing();
        var after = h.Log.Head;

        h.Room.SpeechOnset(1, provisional: true);
        h.Clock.Advance(0.13);
        h.Room.SpeechConfirmed(1);

        Assert.Equal(["play s1", "duck", "stop s1", "unduck"], h.Playback.Calls);
        var s = h.Room.GetSpeech(id);
        Assert.Equal(SpeechState.Interrupted, s.State);
        Assert.Equal(0, s.HeardThrough);
        Assert.Null(h.Room.Status().Floor);
        Assert.Contains("SpeechInterrupted", h.EventTypesSince(before));

        h.Clock.Advance(1);
        h.Room.Utterance("Wait, stop there.", 1);
        var item = Assert.Single(h.Room.Inbox("Atlas", after).Items, i => i.Kind == "speech-interrupted");
        Assert.Equal(id, item.SpeechId);
        Assert.Equal("Here is the second part.", item.Unheard);
    }

    [Fact]
    public void Without_a_provisional_onset_playback_still_stops_at_once()
    {
        var (h, id, _) = Playing();

        h.Room.SpeechOnset(1);

        Assert.Equal(["play s1", "stop s1"], h.Playback.Calls);
        Assert.Equal(SpeechState.Interrupted, h.Room.GetSpeech(id).State);
    }

    [Fact]
    public void A_speech_about_to_play_is_kept_when_the_onset_is_dropped()
    {
        var h = new Harness();
        h.Room.Join("Atlas");
        var s = h.Room.PostSpeech("Atlas", "Done.", replyTo: null);   // granted: synthesis has started, nothing heard yet

        h.Room.SpeechOnset(1, provisional: true);
        h.Room.PlaybackStarted(s.Id);                                  // it starts playing, ducked
        h.Clock.Advance(0.8);
        h.Room.Utterance("", 1);
        h.Room.SentencePlayed(s.Id, 0);
        h.Room.PlaybackDrained(s.Id);

        Assert.Equal(SpeechState.Finished, h.Room.GetSpeech(s.Id).State);
        Assert.Equal(["play s1", "duck", "unduck"], h.Playback.Calls);
    }

    [Fact]
    public void A_speech_about_to_play_is_withdrawn_when_the_onset_is_confirmed()
    {
        var h = new Harness();
        h.Room.Join("Atlas");
        var s = h.Room.PostSpeech("Atlas", "Done.", replyTo: null);

        h.Room.SpeechOnset(1, provisional: true);
        h.Room.SpeechConfirmed(1);

        Assert.Equal(SpeechState.Withdrawn, h.Room.GetSpeech(s.Id).State);
        Assert.Equal(["play s1", "duck", "stop s1", "unduck"], h.Playback.Calls);
    }

    [Fact]
    public void A_provisional_onset_with_nothing_playing_ducks_nothing()
    {
        var h = new Harness();
        h.Room.Join("Atlas");

        h.Room.SpeechOnset(1, provisional: true);
        h.Room.SpeechConfirmed(1);
        h.Room.Utterance("Hello there.", 1);

        Assert.Empty(h.Playback.Calls);
    }

    [Fact]
    public void You_still_hold_the_floor_while_an_onset_is_provisional()
    {
        var (h, id, _) = Playing("One sentence.");
        h.Room.SpeechOnset(1, provisional: true);
        Assert.True(h.Room.Status().UserSpeaking);

        // The ducked speech ends on its own; a speech posted meanwhile waits for you.
        h.Room.SentencePlayed(id, 0);
        h.Room.PlaybackDrained(id);
        var next = h.Room.PostSpeech("Atlas", "Another thing.", replyTo: null);
        h.Clock.Advance(5);
        h.Room.Tick();
        Assert.DoesNotContain("play " + next.Id, h.Playback.Calls);

        // Dropped as noise: the hold is the short gap after any noise, then the waiting speech plays at full level.
        h.Room.Utterance("", 1);
        Assert.Contains("unduck", h.Playback.Calls);
        h.Clock.Advance(1);
        h.Room.Tick();
        Assert.Equal("play " + next.Id, h.Playback.Calls[^1]);
    }

    [Fact]
    public void A_confirmation_for_another_onset_is_ignored()
    {
        var (h, id, _) = Playing();

        h.Room.SpeechOnset(1, provisional: true);
        h.Room.SpeechConfirmed(2);

        Assert.Equal(SpeechState.Playing, h.Room.GetSpeech(id).State);
        Assert.Equal(["play s1", "duck"], h.Playback.Calls);
    }

    [Fact]
    public void A_commit_that_skipped_the_confirmation_still_stops_the_speech()
    {
        var (h, id, _) = Playing();

        h.Room.SpeechOnset(1, provisional: true);
        h.Room.Utterance("Stop.", 1);

        Assert.Equal(SpeechState.Interrupted, h.Room.GetSpeech(id).State);
        Assert.Equal(["play s1", "duck", "stop s1", "unduck"], h.Playback.Calls);
    }
}
