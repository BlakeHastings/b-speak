using BSpeak.Domain;

namespace BSpeak.Domain.Tests;

/// <summary>
/// You pause long enough to end a turn, then carry on: the next utterance continues the first, so agents get
/// the whole thought. And a tentative stop holds the floor longer, so nobody starts talking over you.
/// </summary>
public sealed class ContinuationTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 9, 0, 0, TimeSpan.Zero);

    private static DateTimeOffset At(double seconds) => T0.AddSeconds(seconds);

    private static Room RoomWith(params string[] names)
    {
        var room = new Room();
        foreach (var n in names) room.Join(n, T0);
        room.TakeEvents();
        return room;
    }

    /// <summary>Voice detection fires at <paramref name="onset"/>; the transcript lands at <paramref name="recorded"/>.</summary>
    private static UserSpoke? Say(Room room, string text, double onset, double recorded, bool tentative = false)
    {
        room.BeginUserTurn(At(onset));
        room.RecordUtterance(text, At(recorded), tentative);
        return room.TakeEvents().OfType<UserSpoke>().SingleOrDefault();
    }

    private static string Reply(Room room, string participant, int replyTo) =>
        Assert.Throws<DomainViolation>(() => Speech.Queue("s1", participant, "Sure.", replyTo, room, SpeechRules.Default)).Code;

    [Fact]
    public void Picking_up_within_the_window_merges_and_the_address_follows_the_first_part()
    {
        var room = RoomWith("Atlas", "Nova");
        var first = Say(room, "Atlas, look at the parser", 0, 1)!;
        Assert.Equal((1, "Atlas", (int?)null), (first.UtteranceId, first.AddressedTo, first.Continues));

        var whole = Say(room, "and also the tests.", 2, 3)!;
        Assert.Equal(new UserSpoke(2, "Atlas, look at the parser and also the tests.", "Atlas", "Atlas", Continues: 1), whole);
        Assert.Equal(2, room.LatestRelevantUtterance("Atlas"));
        Assert.Null(room.LatestRelevantUtterance("Nova"));
        Assert.Equal("conversation-moved-on", Reply(room, "Atlas", 1));
    }

    [Fact]
    public void A_second_part_that_names_someone_does_not_steal_the_thought()
    {
        var room = RoomWith("Atlas", "Nova");
        Say(room, "Atlas, look at the parser", 0, 1);
        var whole = Say(room, "Nova, you too.", 2, 3)!;
        Assert.Equal(("Atlas", "Atlas", 1), (whole.AddressedTo, whole.Focus, whole.Continues));
    }

    [Fact]
    public void An_unaddressed_thought_keeps_the_focus_it_started_with()
    {
        var room = RoomWith("Atlas", "Nova");
        Say(room, "Nova, the settings page.", 0, 1);
        room.TakeEvents();

        var part = Say(room, "What do you think about", 10, 11)!;
        Assert.Equal((null, "Nova"), (part.AddressedTo, part.Focus));
        // An agent is granted the floor in the gap (it never plays: you started again first).
        room.RequestFloor("s1", "Atlas");
        room.TryGrantFloor(At(11.8));
        Assert.Equal("Atlas", room.Focus);

        var whole = Say(room, "the save button?", 12, 13)!;
        Assert.Equal(("What do you think about the save button?", null, "Nova", 2), (whole.Text, whole.AddressedTo, whole.Focus, whole.Continues));
        Assert.Equal(3, room.LatestRelevantUtterance("Nova"));
        Assert.Equal("conversation-moved-on", Reply(room, "Nova", 2));
    }

    [Fact]
    public void A_reply_to_the_first_part_is_stale_for_everyone_it_was_meant_for()
    {
        var room = RoomWith("Atlas", "Nova");
        Say(room, "Everyone, quick question", 0, 1);
        var whole = Say(room, "who touched the build?", 2, 3)!;
        Assert.Equal((AddressResolver.Everyone, 1), (whole.AddressedTo, whole.Continues));
        Assert.Equal("conversation-moved-on", Reply(room, "Atlas", 1));
        Assert.Equal("conversation-moved-on", Reply(room, "Nova", 1));
    }

    [Fact]
    public void Starting_again_after_an_agent_began_playing_is_a_new_thought()
    {
        var room = RoomWith("Atlas");
        Say(room, "Atlas, look at the parser.", 0, 1);
        room.AgentStartedSpeaking();
        var next = Say(room, "No, the lexer.", 2, 3)!;
        Assert.Equal((2, "No, the lexer.", (int?)null), (next.UtteranceId, next.Text, next.Continues));
    }

    [Fact]
    public void An_agent_that_starts_playing_after_the_onset_does_not_break_the_continuation()
    {
        var room = RoomWith("Atlas");
        Say(room, "Atlas, look at the parser", 0, 1);
        room.BeginUserTurn(At(2));
        room.AgentStartedSpeaking();                       // during transcription: too late to matter
        room.RecordUtterance("and the lexer.", At(3));
        Assert.Equal(1, room.TakeEvents().OfType<UserSpoke>().Single().Continues);
    }

    [Fact]
    public void Starting_again_after_the_window_is_a_new_thought()
    {
        var room = RoomWith("Atlas");
        Say(room, "Atlas, look at the parser.", 0, 1);
        Assert.Null(Say(room, "And the lexer.", 4.1, 5)!.Continues);
    }

    [Fact]
    public void Chains_keep_merging()
    {
        var room = RoomWith("Atlas");
        Say(room, "Atlas, first", 0, 1);
        Say(room, "then second", 2, 3);
        var third = Say(room, "and third.", 5, 6)!;                 // 2 s after the second part, 5 s after the first
        Assert.Equal(new UserSpoke(3, "Atlas, first then second and third.", "Atlas", "Atlas", Continues: 2), third);
        Assert.Equal("conversation-moved-on", Reply(room, "Atlas", 1));
        Assert.Equal("conversation-moved-on", Reply(room, "Atlas", 2));
    }

    [Fact]
    public void Noise_in_between_neither_breaks_the_chain_nor_extends_the_window()
    {
        var room = RoomWith("Atlas");
        Say(room, "Atlas, look at the parser", 0, 1);
        Assert.Null(Say(room, "", 1.5, 1.7));                        // an abandoned onset
        Assert.Equal(1, Say(room, "and the lexer.", 2.5, 4)!.Continues);

        Say(room, "Atlas, check the docs", 10, 11);
        Say(room, "  ", 13, 13.2);
        Assert.Null(Say(room, "and the readme.", 14.5, 15)!.Continues); // 3.5 s after the utterance, 1.3 s after the noise
    }

    [Fact]
    public void Picking_up_while_the_first_part_is_still_being_transcribed_continues_it()
    {
        var room = RoomWith("Atlas", "Nova");
        room.RequestFloor("s1", "Nova");
        room.BeginUserTurn(At(0));
        room.BeginUserTurn(At(1.2));                                 // you carried on before the transcript landed
        room.RecordUtterance("Atlas, look at the parser", At(1.5));
        Assert.True(room.UserSpeaking);                              // still talking: the floor stays shut
        Assert.Null(room.TryGrantFloor(At(4)));
        room.RecordUtterance("and the lexer.", At(5));
        var spoke = room.TakeEvents().OfType<UserSpoke>().ToList();
        Assert.Equal([null, 1], spoke.Select(s => s.Continues));
        Assert.Equal("Atlas, look at the parser and the lexer.", spoke[1].Text);
        Assert.False(room.UserSpeaking);
    }

    [Fact]
    public void Control_phrases_never_merge_and_end_the_chain()
    {
        var room = RoomWith("Atlas");
        Say(room, "Atlas, look at the parser", 0, 1);
        room.BeginUserTurn(At(2));
        room.RecordUtterance("Stop listening.", At(2.5));
        Assert.Contains(room.TakeEvents(), e => e is ListeningPaused);
        room.BeginUserTurn(At(3));
        room.RecordUtterance("Start listening.", At(3.5));
        Assert.Contains(room.TakeEvents(), e => e is ListeningResumed);
        Assert.Null(Say(room, "and the lexer.", 4, 4.5)!.Continues);

        Say(room, "Atlas, check the docs", 10, 11);
        room.BeginUserTurn(At(12));
        room.RecordUtterance("Hands up.", At(12.5));
        Assert.Contains(room.TakeEvents(), e => e is TurnModeChanged);
        Assert.Null(Say(room, "and the readme.", 13, 13.5)!.Continues);
    }

    [Fact]
    public void Speech_discarded_while_paused_never_merges()
    {
        var room = RoomWith("Atlas");
        Say(room, "Atlas, look at the parser", 0, 1);
        room.PauseListening("cli");
        room.BeginUserTurn(At(1.5));
        room.RecordUtterance("Hi, yes, I can talk.", At(2));
        room.ResumeListening("cli");
        room.TakeEvents();
        Assert.Null(Say(room, "and the lexer.", 2.5, 3)!.Continues);
    }

    [Fact]
    public void In_wake_word_mode_a_continuation_needs_no_wake_word_of_its_own()
    {
        var room = RoomWith("Atlas");
        room.SetMode(ListeningMode.WakeWord, "hey room");
        Say(room, "Hey room, Atlas, look at the parser", 0, 1);
        var whole = Say(room, "and the lexer.", 2, 3)!;
        Assert.Equal(("Atlas, look at the parser and the lexer.", 1), (whole.Text, whole.Continues));

        var again = Say(room, "Hey room, and the docs.", 4, 5)!;     // saying it again is harmless
        Assert.Equal(("Atlas, look at the parser and the lexer. and the docs.", 2), (again.Text, again.Continues));

        room.BeginUserTurn(At(20));
        room.RecordUtterance("and the readme.", At(21));             // too late to continue: needs the wake word
        Assert.Equal(DiscardReason.NoWakeWord, room.TakeEvents().OfType<UtteranceDiscarded>().Single().Reason);
    }

    [Fact]
    public void An_utterance_with_no_onset_is_never_a_continuation()
    {
        var room = RoomWith("Atlas");
        room.RecordUtterance("Atlas, look at the parser", At(1));
        room.RecordUtterance("and the lexer.", At(1.5));
        Assert.Equal([null, null], room.TakeEvents().OfType<UserSpoke>().Select(s => s.Continues));
    }

    [Fact]
    public void A_tentative_stop_holds_the_floor_for_the_tentative_gap()
    {
        var room = RoomWith("Atlas");
        room.RequestFloor("s1", "Atlas");
        Say(room, "Atlas, look at the parser", 0, 1, tentative: true);
        Assert.Null(room.TryGrantFloor(At(1.7)));
        Assert.Null(room.TryGrantFloor(At(2.9)));
        Assert.NotNull(room.TryGrantFloor(At(3)));
    }

    [Fact]
    public void A_normal_stop_holds_the_floor_for_the_user_gap_only()
    {
        var room = RoomWith("Atlas");
        room.RequestFloor("s1", "Atlas");
        Say(room, "Atlas, look at the parser.", 0, 1);
        Assert.Null(room.TryGrantFloor(At(1.6)));
        Assert.NotNull(room.TryGrantFloor(At(1.7)));
    }

    [Fact]
    public void Noise_cannot_cut_a_tentative_hold_short_but_a_final_utterance_replaces_it()
    {
        var room = RoomWith("Atlas");
        room.RequestFloor("s1", "Atlas");
        Say(room, "Atlas, look at the parser", 0, 1, tentative: true);
        Say(room, "", 1.2, 1.3);
        Assert.Null(room.TryGrantFloor(At(2.5)));

        Say(room, "and the lexer.", 2.6, 2.8);                       // you finished: the normal gap from here
        Assert.Null(room.TryGrantFloor(At(3.4)));
        Assert.NotNull(room.TryGrantFloor(At(3.5)));
    }

    [Fact]
    public void Settings_carry_the_window_and_the_tentative_gap()
    {
        var room = new Room(RoomSettings.Default with { ContinuationWindow = TimeSpan.FromSeconds(1), TentativeGap = TimeSpan.FromSeconds(5) });
        room.Join("Atlas", T0);
        room.RequestFloor("s1", "Atlas");
        room.TakeEvents();
        Say(room, "Atlas, look at the parser", 0, 1, tentative: true);
        Assert.Null(Say(room, "and the lexer.", 2.5, 3, tentative: true)!.Continues);
        Assert.Null(room.TryGrantFloor(At(7.9)));
        Assert.NotNull(room.TryGrantFloor(At(8)));
    }
}
