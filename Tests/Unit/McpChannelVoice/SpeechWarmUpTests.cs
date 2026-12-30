using System.Runtime.CompilerServices;
using Domain.Contracts;
using Domain.DTOs.Voice;
using McpChannelVoice.Services.Tts;
using McpChannelVoice.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

public class SpeechWarmUpTests
{
    private readonly WarmedSpeech _speech = new();

    private SpeechWarmUp WarmUp(bool atWake = true) =>
        new(_speech, new TtsSettings { WarmUpAtWake = atWake }, NullLogger<SpeechWarmUp>.Instance);

    [Fact]
    public async Task Start_SaysAWholeSentenceInTheVoice()
    {
        WarmUp().Start("em_santa");

        await Eventually.Until(() => _speech.Finished == 1, "the sentence is said to its end");
        var (text, voice) = _speech.Asked.ShouldHaveSingleItem();
        voice.ShouldBe("em_santa");
        // No shorter than what a reply opens with: a word of it leaves the rest of the model swapped out.
        text.Length.ShouldBeGreaterThan(new StreamingTtsConfig().FirstSegmentMinChars);
    }

    [Fact]
    public async Task Start_WhileOneIsStillGoing_AsksForNoOther()
    {
        _speech.Held = new TaskCompletionSource();
        var warmUp = WarmUp();

        warmUp.Start("em_santa");
        await Eventually.Until(() => _speech.Asked.Count == 1, "the first is asked for");
        warmUp.Start("em_santa");
        _speech.Held.SetResult();
        await Eventually.Until(() => _speech.Finished == 1, "the first ends");
        await Eventually.Settle();

        _speech.Asked.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Start_AfterOneThatFailed_AsksAgain()
    {
        _speech.Fails = true;
        var warmUp = WarmUp();

        warmUp.Start("em_santa");
        await Eventually.Until(() => _speech.Asked.Count == 1, "the first is asked for");

        await Eventually.Until(
            () =>
            {
                warmUp.Start("em_santa");
                return _speech.Asked.Count > 1;
            },
            "the next wake asks again");
    }

    [Fact]
    public async Task Start_TurnedOff_AsksForNothing()
    {
        WarmUp(atWake: false).Start("em_santa");
        await Eventually.Settle();

        _speech.Asked.ShouldBeEmpty();
    }
}

// Kokoro as a warm-up reaches it: what it was asked to say, and how many it was heard out on.
internal sealed class WarmedSpeech : ITextToSpeech
{
    private readonly List<(string Text, string? Voice)> _asked = [];
    private int _finished;

    public TaskCompletionSource? Held { get; set; }
    public bool Fails { get; set; }
    public int Finished => Volatile.Read(ref _finished);

    public IReadOnlyList<(string Text, string? Voice)> Asked
    {
        get
        {
            lock (_asked)
            { return [.. _asked]; }
        }
    }

    public async IAsyncEnumerable<AudioChunk> SynthesizeAsync(
        string text, SynthesisOptions options, [EnumeratorCancellation] CancellationToken ct)
    {
        lock (_asked)
        { _asked.Add((text, options.Voice)); }
        if (Fails)
        {
            throw new HttpRequestException("the speech server is not there");
        }

        if (Held is { } held)
        {
            await held.Task.WaitAsync(ct);
        }

        yield return new AudioChunk { Data = new byte[2], Format = AudioFormat.WyomingStandard };
        Interlocked.Increment(ref _finished);
    }
}