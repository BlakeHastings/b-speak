using BSpeak.Infrastructure.Audio;
using static BSpeak.Infrastructure.Tests.EarlyTranscriptionTests;

namespace BSpeak.Infrastructure.Tests;

/// <summary>Issue #56: a turn ends early only when Smart Turn and the transcript agree, and by silence in every other case.</summary>
public sealed class EarlyEndTests
{
    private const int Speech = 20;
    private const int Quiet = 6;   // 200 ms in windows: transcription starts
    private const int Ask = 16;    // 500 ms: Smart Turn is first asked
    private const int Early = 19;  // 600 ms: the earliest end
    private const int Full = 23;   // 750 ms: the silence ends it

    private static Func<float[], Task<float>> Says(float p) => _ => Task.FromResult(p);

    private static async Task<Rig> Paused(Func<float[], Task<float>> judge, string? text, int windows = Early - 1, UserFloor? floor = null)
    {
        var rig = new Rig(floor: floor, earlyEnd: new EarlyEnd(new EarlyEndOptions(), judge));
        await rig.Speak(Speech);
        await rig.Pause(Quiet);
        await Rig.Until(() => rig.Stt.Count == 1);
        if (text is not null)
        {
            rig.Stt[0].Text.SetResult(text);
            await Task.Delay(50); // the pipeline sees the run complete a moment after the engine does
        }
        await rig.Pause(windows - Quiet);
        return rig;
    }

    [Fact]
    public async Task It_ends_at_the_minimum_when_both_agree_and_the_transcript_goes_out_at_once()
    {
        await using var rig = await Paused(Says(0.9f), "All done.");
        Assert.Empty(rig.Commits);
        await rig.Pause(1);
        Assert.Equal([Speech + Early - 1], rig.Commits);
        Assert.Equal(608, rig.Results[^1].EarlyAfterMs);
        await Rig.Until(() => rig.Utterances.Count == 1);
        Assert.Equal(["All done."], rig.Utterances);
        Assert.Equal(1, rig.Stt.Count);
        await rig.Pause(Full); // and only once
        Assert.Single(rig.Commits);
    }

    [Theory]
    [InlineData(0.69f, "All done.")] // Smart Turn is not sure
    [InlineData(0.9f, "and then we")] // the text is not a sentence
    [InlineData(0.9f, "Well...")]
    [InlineData(0.9f, "")]
    [InlineData(0.9f, null)] // the text is not there yet
    public async Task Otherwise_the_silence_ends_the_turn_as_it_always_did(float probability, string? text)
    {
        await using var rig = await Paused(Says(probability), text, Full - 1);
        Assert.Empty(rig.Commits);
        await rig.Pause(1);
        Assert.Equal([Speech + Full - 1], rig.Commits);
        Assert.Null(rig.Results[^1].EarlyAfterMs);
    }

    [Fact]
    public async Task A_failing_model_leaves_every_turn_to_the_silence_and_is_not_asked_again()
    {
        var asked = 0;
        await using var rig = await Paused(_ => { asked++; throw new InvalidOperationException("no model"); }, "All done.", Full);
        Assert.Equal([Speech + Full - 1], rig.Commits);
        await rig.Speak(Speech);
        await rig.Pause(Full);
        Assert.Equal(2, rig.Commits.Count);
        Assert.Equal(Speech + Full, rig.Commits[1] - rig.Commits[0]);
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task An_answer_about_a_pause_that_is_over_is_not_used()
    {
        var answers = new List<TaskCompletionSource<float>>();
        await using var rig = await Paused(_ =>
        {
            var answer = new TaskCompletionSource<float>();
            answers.Add(answer);
            return answer.Task;
        }, "The first half.", Ask + 1);
        Assert.Single(answers); // one call at a time
        await rig.Speak(Speech);
        answers[0].SetResult(1f);
        await rig.Pause(Quiet);
        await Rig.Until(() => rig.Stt.Count == 2);
        rig.Stt[1].Text.SetResult("The first half. And the rest.");
        await rig.Pause(Full - 1 - Quiet);
        Assert.Empty(rig.Commits);
        await rig.Pause(1);
        Assert.Single(rig.Commits);
        await Rig.Until(() => rig.Utterances.Count == 1);
        Assert.Equal(["The first half. And the rest."], rig.Utterances);
    }

    [Fact]
    public async Task The_floor_opens_when_it_would_have_without_the_early_end()
    {
        async Task<long> OpensAt(float shipSays)
        {
            var releases = new List<float>();
            var floor = new UserFloor(new FloorOptions(), new AudioOptions().OnsetThreshold, audio => { releases.Add(audio.Length); return Task.FromResult(0.9f); });
            await using var rig = await Paused(Says(shipSays), "All done.", Full, floor);
            var windows = (long)Full;
            while (releases.Count == 0 && windows < 100) { await rig.Pause(1); windows++; }
            Assert.Equal(shipSays > 0.5f ? Early : Full, rig.Commits[0] - Speech + 1);
            return windows;
        }

        Assert.Equal(await OpensAt(0f), await OpensAt(1f));
    }

    [Theory]
    [InlineData("Run the tests.", true)]
    [InlineData("Is it done? ", true)]
    [InlineData("Run the tests", false)]
    [InlineData("Run the tests,", false)]
    [InlineData("So...", false)]
    [InlineData(" ", false)]
    public void Only_a_finished_sentence_counts(string text, bool ends) => Assert.Equal(ends, EarlyEnd.EndsSentence(text));
}
