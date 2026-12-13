namespace BSpeak.Domain;

public enum LeaveReason { Left, TimedOut }

public enum DiscardReason
{
    /// <summary>No words in the transcript (noise, a cough).</summary>
    Empty,

    /// <summary>Listening is paused; only the resume phrase is accepted.</summary>
    Paused,

    /// <summary>Wake-word mode, and the utterance did not start with the wake word.</summary>
    NoWakeWord,

    /// <summary>A control phrase that changed nothing, for example "start listening" while already listening.</summary>
    Control,
}

public enum WithdrawReason
{
    Withdrawn,
    ParticipantLeft,

    /// <summary>Text to speech or the audio device failed before any of it played.</summary>
    PlaybackFailed,

    /// <summary>It had the floor but had not started playing when the user began talking.</summary>
    Interrupted,

    /// <summary>It was still waiting when the user said something new, so it may no longer fit.</summary>
    UserSpoke,
}

// Room
public sealed record ParticipantJoined(string Name, string Voice) : DomainEvent { public override string Stream => "room"; }
public sealed record ParticipantLeft(string Name, LeaveReason Reason) : DomainEvent { public override string Stream => "room"; }
public sealed record VoiceChanged(string Name, string Voice) : DomainEvent { public override string Stream => "room"; }
public sealed record ListeningPaused(string By) : DomainEvent { public override string Stream => "room"; }
public sealed record ListeningResumed(string By) : DomainEvent { public override string Stream => "room"; }
public sealed record ListeningModeChanged(ListeningMode Mode, string? WakeWord) : DomainEvent { public override string Stream => "room"; }
public sealed record UserStartedSpeaking : DomainEvent { public override string Stream => "room"; }
/// <param name="Continues">The utterance this one continues: you picked up again after a short pause, so this one carries the whole thought and replaces it.</param>
public sealed record UserSpoke(int UtteranceId, string Text, string? AddressedTo, string? Focus, int? Continues = null) : DomainEvent { public override string Stream => "room"; }
public sealed record UtteranceDiscarded(DiscardReason Reason) : DomainEvent { public override string Stream => "room"; }
public sealed record FloorGranted(string SpeechId, string Participant) : DomainEvent { public override string Stream => "room"; }

// Handoff
public sealed record HandoffPosted(string HandoffId, string From, string Text, int? UtteranceId) : DomainEvent { public override string Stream => $"handoff:{HandoffId}"; }
public sealed record HandoffUpdated(string HandoffId, string From, string By, HandoffStatus Status, string? Note) : DomainEvent { public override string Stream => $"handoff:{HandoffId}"; }

// Speech
public sealed record SpeechQueued(string SpeechId, string Participant, string Text, int? ReplyTo) : DomainEvent { public override string Stream => $"speech:{SpeechId}"; }
public sealed record PlaybackStarted(string SpeechId, string Participant, string Voice) : DomainEvent { public override string Stream => $"speech:{SpeechId}"; }
public sealed record PlaybackFinished(string SpeechId, string Participant) : DomainEvent { public override string Stream => $"speech:{SpeechId}"; }
public sealed record SpeechInterrupted(string SpeechId, string Participant, int HeardThrough, string HeardText) : DomainEvent { public override string Stream => $"speech:{SpeechId}"; }
public sealed record SpeechWithdrawn(string SpeechId, string Participant, WithdrawReason Reason) : DomainEvent { public override string Stream => $"speech:{SpeechId}"; }

// Hands up
public sealed record TurnModeChanged(TurnMode Mode, string By) : DomainEvent { public override string Stream => "room"; }
public sealed record HandRaised(string SpeechId, string Participant) : DomainEvent { public override string Stream => "room"; }
public sealed record HandCalledOn(string SpeechId, string Participant, string By) : DomainEvent { public override string Stream => "room"; }

/// <summary>You asked who has a hand up; the room answers out loud.</summary>
public sealed record HandsAsked : DomainEvent { public override string Stream => "room"; }

public sealed record SpeechRevised(string SpeechId, string Participant, string Text) : DomainEvent { public override string Stream => $"speech:{SpeechId}"; }
