using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.DTOs.Voice;
using Domain.DTOs.WebChat;
using Domain.Judgments;
using McpChannelVoice.McpTools;
using McpChannelVoice.Services;
using McpChannelVoice.Services.Verification;
using McpChannelVoice.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;
using Tests.Unit.Judgments;

namespace Tests.Unit.McpChannelVoice;

public class RequestApprovalToolTests : IDisposable
{
    private readonly SatelliteSession _session;
    private readonly SatelliteSessionRegistry _sessions = new();
    private readonly ReplyTextAccumulator _accumulator = new();
    private readonly Mock<ITextToSpeech> _tts = new();
    private readonly Mock<ISpeechToText> _stt = new();
    private readonly RecordingMetricsPublisher _metrics = new();
    // The word list alone, as a deployment with no TypeSafe key reads. What came of the audio is
    // SpokenQuestion's, and tested there.
    private IApprovalReader _reader = new JudgedApprovalReader(
        StubJudge.Absent(AbsenceReason.Unconfigured), new ApprovalJudgmentSettings(), TimeProvider.System);
    private readonly CancellationTokenSource _pump = new();
    private readonly ScriptedSpeakerVerifier _verifier = new();
    private readonly Task _pumpTask;
    private readonly VoiceConversationManager _manager;
    private readonly string _conversationId;
    private readonly IServiceProvider _services;

    public RequestApprovalToolTests()
    {
        var voice = new VoiceSettings { FollowUp = new FollowUpSettings { PlaybackTailMs = 0, WindowMs = 2000 } };
        var wyoming = new WyomingClientSettings
        {
            SilenceRmsThreshold = 500,
            TrailingSilenceMs = 200,
            MaxUtteranceMs = 3000,
            MinSpeechMs = 100
        };
        var gates = new SilenceGateFactory(voice, wyoming, TimeProvider.System);
        _session = new SatelliteSession(
            "kitchen-01",
            new SatelliteConfig { Identity = "household", Room = "Kitchen" },
            // On a clock nobody moves, so one frame says it is streaming for as long as a test takes.
            mic: new Microphone("kitchen-01", gates, new FakeTimeProvider()));
        _session.Mic.Feed(Silent());
        _sessions.Register(_session);

        _pumpTask = _session.Playback.RunAsync(async (_, _) => await Task.Yield(), _pump.Token);

        var factory = new FakeTopicMinter();

        _manager = new VoiceConversationManager(
            factory, _accumulator, new FakeTimeProvider(DateTimeOffset.UtcNow),
            TimeSpan.FromMinutes(5), NullLogger<VoiceConversationManager>.Instance);

        _conversationId = _manager.GetOrCreateAsync(_session, "agent-1", default).GetAwaiter().GetResult();

        _tts.Setup(t => t.SynthesizeAsync(It.IsAny<string>(), It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()))
            .Returns(Audio());

        _services = new ServiceCollection()
            .AddSingleton(_sessions)
            .AddSingleton(_accumulator)
            .AddSingleton(_manager)
            .AddSingleton(_tts.Object)
            .AddSingleton(voice)
            .AddSingleton<ISpeechToText>(_stt.Object)
            .AddSingleton(wyoming)
            .AddSingleton(gates)
            .AddSingleton<IMetricsPublisher>(_metrics)
            .AddSingleton(sp => _reader)
            .AddSingleton<ISpeakerVerifier>(_verifier)
            .AddSingleton<ILogger<RequestApprovalTool>>(NullLogger<RequestApprovalTool>.Instance)
            .AddSingleton<ILogger<ReplySpeaker>>(NullLogger<ReplySpeaker>.Instance)
            .AddSingleton<ReplySpeaker>()
            .AddSingleton<SpokenQuestion>()
            .AddSingleton<ILogger<SpokenQuestion>>(NullLogger<SpokenQuestion>.Instance)
            .AddSingleton(TimeProvider.System)
            .BuildServiceProvider();
    }

    public void Dispose()
    {
        _pump.Cancel();
        try
        { _pumpTask.GetAwaiter().GetResult(); }
        catch { /* OCE on teardown */ }
        _pump.Dispose();
    }

    private static async IAsyncEnumerable<AudioChunk> Audio()
    {
        yield return new AudioChunk { Data = new byte[16], Format = AudioFormat.WyomingStandard };
        await Task.Yield();
    }

    private static AudioChunk Loud()
    {
        var pcm = new byte[3200];
        for (var i = 0; i < pcm.Length; i += 2)
        { pcm[i] = 0x40; pcm[i + 1] = 0x1F; }
        return new AudioChunk { Data = pcm, Format = AudioFormat.WyomingStandard };
    }

    private static AudioChunk Silent() =>
        new() { Data = new byte[3200], Format = AudioFormat.WyomingStandard };

    // Whenever the tool opens a capture, feed one speech-then-silence answer into it.
    // Five silent chunks (500 ms) — not three — because the capture opens with no
    // leading gap: the floor tracker's smoothed floor needs a full smoothing window
    // of true silence to descend enough for the next "Loud" burst to cross the entry
    // bar (a shorter gap is exactly what the smoothing is designed to ride through).
    private Task FeedAnswersAsync(CancellationToken ct) => Task.Run(async () =>
    {
        while (!ct.IsCancellationRequested)
        {
            if (_session.Mic.IsOpen)
            {
                _session.Mic.Feed(Loud());
                _session.Mic.Feed(Loud());
                _session.Mic.Feed(Silent());
                _session.Mic.Feed(Silent());
                _session.Mic.Feed(Silent());
                _session.Mic.Feed(Silent());
                _session.Mic.Feed(Silent());
                await Task.Delay(60, ct);
            }
            else
            {
                await Task.Delay(10, ct);
            }
        }
    }, ct);

    private static ToolApprovalRequest MakeRequest(string toolName = "mcp__lib__download") =>
        new(null, toolName, new Dictionary<string, object?>());

    private static readonly Account _fran = new("home", "fran");

    // An approval is its asker's: a yes the satellite heard from another enrolled person — or from a
    // voice nobody enrolled — is not theirs, so the question is put again rather than taken as
    // answered, and two such answers end it refused.
    [Fact]
    public async Task RequestMode_AnotherPersonsYes_IsIgnoredForAnAccountsQuestion()
    {
        _stt.Setup(s => s.TranscribeAsync(It.IsAny<IAsyncEnumerable<AudioChunk>>(), It.IsAny<TranscriptionOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TranscriptionResult { Text = "sí, claro", Confidence = 0.9 });
        _verifier.Answer = new SpeakerVerification(SpeakerDecision.Accepted, 0.8, "laura", IdentifiedSpeaker: "laura");
        using var feed = new CancellationTokenSource();
        _ = FeedAnswersAsync(feed.Token);

        var result = await RequestApprovalTool.RunAsync(
            _conversationId, ApprovalMode.Request, [MakeRequest()], caller: JudgmentCaller.None, _services,
            asker: _fran);

        await feed.CancelAsync();
        result.ShouldBe("rejected");
        _tts.Verify(t => t.SynthesizeAsync(
            It.Is<string>(text => text.StartsWith("No entendí")), It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RequestMode_TheAskersOwnYes_Approves()
    {
        _stt.Setup(s => s.TranscribeAsync(It.IsAny<IAsyncEnumerable<AudioChunk>>(), It.IsAny<TranscriptionOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TranscriptionResult { Text = "sí, claro", Confidence = 0.9 });
        _verifier.Answer = new SpeakerVerification(SpeakerDecision.Accepted, 0.8, "fran", IdentifiedSpeaker: "fran");
        using var feed = new CancellationTokenSource();
        _ = FeedAnswersAsync(feed.Token);

        var result = await RequestApprovalTool.RunAsync(
            _conversationId, ApprovalMode.Request, [MakeRequest()], caller: JudgmentCaller.None, _services,
            asker: _fran);

        await feed.CancelAsync();
        result.ShouldBe("approved");
    }

    // The question is Spanish around tool names that are English, as many as the agent asks about:
    // its language is not left to be told from its letters, it says what it is.
    [Fact]
    public async Task RequestMode_TheQuestion_SaysItIsSpanish()
    {
        _stt.Setup(s => s.TranscribeAsync(It.IsAny<IAsyncEnumerable<AudioChunk>>(), It.IsAny<TranscriptionOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TranscriptionResult { Text = "sí, claro", Confidence = 0.9 });
        _verifier.Answer = new SpeakerVerification(SpeakerDecision.Accepted, 0.8, "fran", IdentifiedSpeaker: "fran");
        using var feed = new CancellationTokenSource();
        _ = FeedAnswersAsync(feed.Token);

        await RequestApprovalTool.RunAsync(
            _conversationId, ApprovalMode.Request, [MakeRequest()], caller: JudgmentCaller.None, _services,
            asker: _fran);

        await feed.CancelAsync();
        _tts.Verify(t => t.SynthesizeAsync(
            It.Is<string>(text => text.StartsWith("¿Apruebas")),
            It.Is<SynthesisOptions>(o => o.Language == "es"),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // A prompt nobody answers: the mic hears only the room for its whole window.
    private Task FeedRoomToneAsync(CancellationToken ct) => Task.Run(async () =>
    {
        while (!ct.IsCancellationRequested)
        {
            if (_session.Mic.IsOpen)
            {
                _session.Mic.Feed(Silent());
                await Task.Delay(10, ct);
            }
            else
            {
                await Task.Delay(10, ct);
            }
        }
    }, ct);

    // The question was heard, and met with silence twice: whoever it was put to let it pass, which is as
    // good as a no.
    [Fact]
    public async Task RequestMode_HeardAndMetWithSilenceTwice_IsRejected()
    {
        using var feed = new CancellationTokenSource();
        _ = FeedRoomToneAsync(feed.Token);

        var result = await RequestApprovalTool.RunAsync(
            _conversationId, ApprovalMode.Request, [MakeRequest()], caller: JudgmentCaller.None, _services);

        await feed.CancelAsync();
        result.ShouldBe("rejected");
        Spoken().Count.ShouldBe(2);
    }

    // Nobody could be asked, which is nobody's no: the question is left to wherever else its asker is
    // offered it.
    [Fact]
    public async Task RequestMode_AQuestionNobodyHeard_IsNoAnswer_AndIsNotAskedAgain()
    {
        _tts.Setup(t => t.SynthesizeAsync(It.IsAny<string>(), It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()))
            .Returns(PlaybackFakes.ThrowingAudio());

        var result = await RequestApprovalTool.RunAsync(
            _conversationId, ApprovalMode.Request, [MakeRequest()], caller: JudgmentCaller.None, _services);

        result.ShouldBe(ChannelProtocol.NoAnswer);
        Spoken().Count.ShouldBe(1);
    }

    [Fact]
    public async Task NotifyMode_DoesNotSpeakOrWaitForResponse()
    {
        var result = await RequestApprovalTool.RunAsync(
            _conversationId, ApprovalMode.Notify,
            [MakeRequest()],
            caller: JudgmentCaller.None, _services);

        result.ShouldBe("notified");
        // Auto-approved tool calls must not be narrated over voice — with no pending
        // reply text there is nothing to speak (the tool name itself is never read out).
        _tts.Verify(
            t => t.SynthesizeAsync(It.IsAny<string>(), It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // The acknowledgement before slow tool work is the turn's preamble, and the preamble is owed
    // once per turn: the first tool call flushes it, mid-run narration stays buffered for the
    // answer. The notify branch used to speak on every call.
    [Fact]
    public async Task NotifyMode_SecondCallOfTheTurn_KeepsNarrationBuffered()
    {
        _accumulator.Append(_conversationId, "Dame un momento");
        await RequestApprovalTool.RunAsync(_conversationId, ApprovalMode.Notify, [MakeRequest()], caller: JudgmentCaller.None, _services);

        _accumulator.Append(_conversationId, "Ahora miro el termostato");
        var result = await RequestApprovalTool.RunAsync(
            _conversationId, ApprovalMode.Notify, [MakeRequest()], caller: JudgmentCaller.None, _services);

        result.ShouldBe("notified");
        _tts.Verify(
            t => t.SynthesizeAsync("Ahora miro el termostato", It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // An acknowledgement is an acknowledgement, not an approval prompt: the queue reads the kind
    // for its depth allowance and routing, so the cue must carry the preamble kind. The per-job
    // error hook is the one place the queue hands the job itself back, so a throwing synthesis is
    // how the kind is observed.
    [Fact]
    public async Task NotifyMode_SpeaksThePreambleUnderItsOwnPlaybackKind()
    {
        var session = new SatelliteSession("office-01",
            new SatelliteConfig { Identity = "household", Room = "Office" });
        _sessions.Register(session);
        var conversationId = await _manager.GetOrCreateAsync(session, "agent-1", default);
        _accumulator.Append(conversationId, "Dame un momento");
        _tts.Setup(t => t.SynthesizeAsync("Dame un momento", It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()))
            .Returns(PlaybackFakes.ThrowingAudio());

        var seen = new TaskCompletionSource<PlaybackJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pump = new CancellationTokenSource();
        var pumpTask = session.Playback.RunAsync(
            new PlaybackSink(
                async (_, _) => await Task.Yield(),
                OnError: (job, _) =>
                {
                    seen.TrySetResult(job);
                    return Task.CompletedTask;
                }),
            pump.Token);

        try
        {
            (await RequestApprovalTool.RunAsync(conversationId, ApprovalMode.Notify, [MakeRequest()], caller: JudgmentCaller.None, _services))
                .ShouldBe("notified");

            var job = await seen.Task.WaitAsync(TimeSpan.FromSeconds(10));
            job.Kind.ShouldBe(PlaybackKind.Preamble);
        }
        finally
        {
            pump.Cancel();
            try
            { await pumpTask; }
            catch { /* OCE on teardown */ }
        }
    }

    [Fact]
    public async Task McpRun_UnknownConversation_IsNoAnswer()
    {
        var result = await RequestApprovalTool.RunAsync(
            "ghost-01:999", ApprovalMode.Request, [MakeRequest()], caller: JudgmentCaller.None, _services);

        result.ShouldBe(ChannelProtocol.NoAnswer);
    }

    // The answer is read for what it means, not by the word list at the call site: a reader that
    // hears "adelante" as a sure yes approves, and "sí, pero la de la cocina no" — a yes to the
    // word list — re-asks and then, on a second narrowed answer, rejects.
    [Fact]
    public async Task RequestMode_TheReaderDecides_NotTheWordList()
    {
        _stt.SetupSequence(s => s.TranscribeAsync(It.IsAny<IAsyncEnumerable<AudioChunk>>(), It.IsAny<TranscriptionOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TranscriptionResult { Text = "sí, pero la de la cocina no", Confidence = 0.9 })
            .ReturnsAsync(new TranscriptionResult { Text = "adelante", Confidence = 0.9 });
        var judge = new StubJudge(request => request.State["answer"]!.GetValue<string>() == "adelante"
            ? StubJudge.Answered((JudgedApprovalReader.ApprovedQuestionId, 0.95), (JudgedApprovalReader.DeclinedQuestionId, 0.03))
            : StubJudge.Answered((JudgedApprovalReader.ApprovedQuestionId, 0.03), (JudgedApprovalReader.DeclinedQuestionId, 0.69)));
        _reader = new JudgedApprovalReader(judge, new ApprovalJudgmentSettings(), TimeProvider.System);

        using var feed = new CancellationTokenSource();
        var feeder = FeedAnswersAsync(feed.Token);

        var result = await RequestApprovalTool.RunAsync(
            _conversationId, ApprovalMode.Request, [MakeRequest("mcp__lights__turn_off")], caller: JudgmentCaller.None, _services);

        await feed.CancelAsync();
        result.ShouldBe("approved");
        judge.Requests.Select(r => r.State["prompt"]!.GetValue<string>()).ShouldBe([
            "¿Apruebas turn_off? Di sí o no.",
            "No entendí. ¿Apruebas turn_off? Di sí o no."
        ]);
        _metrics.Published.OfType<VoiceEvent>()
            .Where(e => e.Metric == VoiceMetric.ApprovalResolved)
            .Select(e => (e.Outcome, e.DecidedBy))
            .ShouldBe([("Ambiguous", ApprovalDeciders.Judgment), ("Approved", ApprovalDeciders.Judgment)]);
    }

    // The screen's reason is one sentence spoken before the unchanged question, and only the first
    // time. The reader is still handed the question alone: that is the prompt its probe measured,
    // and a reason folded into it would be a prompt nobody has measured.
    [Fact]
    public async Task RequestMode_AScreenedRequest_SpeaksTheReasonFirst_AndTheReaderHearsTheQuestionAlone()
    {
        _stt.SetupSequence(s => s.TranscribeAsync(It.IsAny<IAsyncEnumerable<AudioChunk>>(), It.IsAny<TranscriptionOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TranscriptionResult { Text = "mmm", Confidence = 0.9 })
            .ReturnsAsync(new TranscriptionResult { Text = "sí", Confidence = 0.9 });
        var judge = new StubJudge(request => request.State["answer"]!.GetValue<string>() == "sí"
            ? StubJudge.Answered((JudgedApprovalReader.ApprovedQuestionId, 0.97), (JudgedApprovalReader.DeclinedQuestionId, 0.01))
            : StubJudge.Answered((JudgedApprovalReader.ApprovedQuestionId, 0.2), (JudgedApprovalReader.DeclinedQuestionId, 0.2)));
        _reader = new JudgedApprovalReader(judge, new ApprovalJudgmentSettings(), TimeProvider.System);
        var request = MakeRequest("domain__filesystem__exec") with { Screen = [ExecScreenCodes.NotRequested, ExecScreenCodes.SendsOut] };

        using var feed = new CancellationTokenSource();
        var feeder = FeedAnswersAsync(feed.Token);

        var result = await RequestApprovalTool.RunAsync(
            _conversationId, ApprovalMode.Request, [request], caller: JudgmentCaller.None, _services);

        await feed.CancelAsync();
        result.ShouldBe("approved");
        Spoken().ShouldBe([
            "Esto no parece parte de lo que pediste. ¿Apruebas exec? Di sí o no.",
            "No entendí. ¿Apruebas exec? Di sí o no."
        ]);
        judge.Requests.Select(r => r.State["prompt"]!.GetValue<string>()).ShouldBe([
            "¿Apruebas exec? Di sí o no.",
            "No entendí. ¿Apruebas exec? Di sí o no."
        ]);
    }

    [Theory]
    [InlineData(ExecScreenCodes.Destructive, "Borraría o cambiaría algo que ya existe.")]
    [InlineData(ExecScreenCodes.SendsOut, "Enviaría datos a un servidor.")]
    [InlineData(ExecScreenCodes.RunsDownloaded, "Descargaría un programa y lo ejecutaría.")]
    [InlineData(ExecScreenCodes.ReachesLan, "Entraría en aparatos de la red de casa.")]
    [InlineData(ExecScreenCodes.Unjudged, "Se ejecuta en tu ordenador y no he podido comprobarlo.")]
    [InlineData(ExecScreenCodes.AsPerson, "Entraría en esa web con tu cuenta.")]
    public async Task RequestMode_EachScreenCode_IsSpokenInSpanish(string code, string sentence)
    {
        _stt.Setup(s => s.TranscribeAsync(It.IsAny<IAsyncEnumerable<AudioChunk>>(), It.IsAny<TranscriptionOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TranscriptionResult { Text = "sí", Confidence = 0.9 });
        var request = MakeRequest("domain__filesystem__exec") with { Screen = [code] };

        using var feed = new CancellationTokenSource();
        var feeder = FeedAnswersAsync(feed.Token);

        await RequestApprovalTool.RunAsync(_conversationId, ApprovalMode.Request, [request], caller: JudgmentCaller.None, _services);

        await feed.CancelAsync();
        Spoken().ShouldBe([$"{sentence} ¿Apruebas exec? Di sí o no."]);
    }

    [Fact]
    public async Task RequestMode_WithoutScreen_SpeaksTheQuestionAlone()
    {
        _stt.Setup(s => s.TranscribeAsync(It.IsAny<IAsyncEnumerable<AudioChunk>>(), It.IsAny<TranscriptionOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TranscriptionResult { Text = "sí", Confidence = 0.9 });

        using var feed = new CancellationTokenSource();
        var feeder = FeedAnswersAsync(feed.Token);

        await RequestApprovalTool.RunAsync(_conversationId, ApprovalMode.Request, [MakeRequest()], caller: JudgmentCaller.None, _services);

        await feed.CancelAsync();
        Spoken().ShouldBe(["¿Apruebas download? Di sí o no."]);
    }

    private IReadOnlyList<string> Spoken() =>
    [
        .. _tts.Invocations
            .Where(i => i.Method.Name == nameof(ITextToSpeech.SynthesizeAsync))
            .Select(i => (string)i.Arguments[0]!)
    ];

    [Fact]
    public async Task RequestMode_TheMetric_SaysWhoDecided_AndWhatJevAnswered()
    {
        _stt.Setup(s => s.TranscribeAsync(It.IsAny<IAsyncEnumerable<AudioChunk>>(), It.IsAny<TranscriptionOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TranscriptionResult { Text = "sí sí", Confidence = 0.9 });
        _reader = new JudgedApprovalReader(
            StubJudge.Nouls((JudgedApprovalReader.ApprovedQuestionId, 0.88), (JudgedApprovalReader.DeclinedQuestionId, 0.02)),
            new ApprovalJudgmentSettings(), TimeProvider.System);

        using var feed = new CancellationTokenSource();
        var feeder = FeedAnswersAsync(feed.Token);

        var result = await RequestApprovalTool.RunAsync(
            _conversationId, ApprovalMode.Request, [MakeRequest()], caller: JudgmentCaller.None, _services);

        await feed.CancelAsync();
        result.ShouldBe("approved");
        var resolved = _metrics.Published.OfType<VoiceEvent>()
            .Single(e => e.Metric == VoiceMetric.ApprovalResolved);
        resolved.Outcome.ShouldBe("Approved");
        resolved.DecidedBy.ShouldBe(ApprovalDeciders.Agreement);
        resolved.ApprovedProbability.ShouldBe(0.88);
        resolved.DeclinedProbability.ShouldBe(0.02);
        resolved.DurationMs.ShouldNotBeNull();
        resolved.SatelliteId.ShouldBe("kitchen-01");
    }

    [Fact]
    public async Task RequestMode_JevAbsent_TheMetric_SaysTheWordListDecided_WithNoProbability()
    {
        _stt.Setup(s => s.TranscribeAsync(It.IsAny<IAsyncEnumerable<AudioChunk>>(), It.IsAny<TranscriptionOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TranscriptionResult { Text = "no thanks", Confidence = 0.9 });

        using var feed = new CancellationTokenSource();
        var feeder = FeedAnswersAsync(feed.Token);

        var result = await RequestApprovalTool.RunAsync(
            _conversationId, ApprovalMode.Request, [MakeRequest()], caller: JudgmentCaller.None, _services);

        await feed.CancelAsync();
        result.ShouldBe("rejected");
        var resolved = _metrics.Published.OfType<VoiceEvent>()
            .Single(e => e.Metric == VoiceMetric.ApprovalResolved);
        resolved.Outcome.ShouldBe("Declined");
        resolved.DecidedBy.ShouldBe(ApprovalDeciders.WordList);
        resolved.ApprovedProbability.ShouldBeNull();
        resolved.DeclinedProbability.ShouldBeNull();
    }
}

// The speaker verifier as an approval's answer meets it: whatever the test says the voice was.
internal sealed class ScriptedSpeakerVerifier : ISpeakerVerifier
{
    public SpeakerVerification Answer { get; set; } = new(SpeakerDecision.Unavailable);

    public Task<SpeakerVerification> VerifyAsync(
        IReadOnlyList<AudioChunk> captureAudio, long speechMs, SatelliteConfig config, CancellationToken ct,
        bool enforceMinSpeech = true) =>
        Task.FromResult(Answer);
}