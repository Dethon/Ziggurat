using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.McpTools;
using Shouldly;
using Tests.Unit.McpChannelSignalR.Fixtures;

namespace Tests.Unit.McpChannelSignalR;

// A page tells a turn's end by the wire alone: people's turns follow one another on it, and a service's runs beside
// them, its words among theirs. Read here as a page of today reads it, from the stream's state and then its wire.
public sealed partial class ChatHubQueueTests
{
    [Fact]
    public async Task AFireBesideAReply_SaysItsWordsAndItsEndAreAServices_WhicheverEndsFirst()
    {
        var page = await AskedAsync("first");
        await StreamAsync("one, ");
        await FireAsync("water the plants");
        await StreamAsync("the plants, ", agentInitiated: true);
        await StreamAsync("two");
        await EndAsync(agentInitiated: true);
        await StreamAsync("three");
        await FireAsync("summarize my mail");
        await EndAsync();
        await StreamAsync("no mail", agentInitiated: true);
        await EndAsync(agentInitiated: true);

        await page.Ended;
        Turns(page.Chunks()).ShouldBe([
            "agent: one, ", "announced: water the plants", "fire agent: the plants, ", "agent: two", "fire end",
            "agent: three", "announced: summarize my mail", "end", "fire agent: no mail", "fire end"
        ]);
    }

    [Fact]
    public async Task AQueuedMessage_IsWrittenOnlyOnceTheTurnBeforeItHasSaidItsEnd()
    {
        var page = await AskedAsync("first");
        (await HubFor(CallerAs("marta", "session-2"), "Marta").EnqueueMessage(TopicId, "second", "c-2", null)).ShouldBeTrue();
        await StreamAsync("answer one");
        await EndAsync();
        await AgentWasSentAsync("second");
        await StreamAsync("answer two");
        await EndAsync();

        await page.Ended;
        Turns(page.Chunks()).ShouldBe(["agent: answer one", "end", "user: second", "agent: answer two", "end"]);
    }

    // A turn has one end however it goes: a failed one says its error first, and one refused as it starts no less.
    [Theory]
    [InlineData("the agent's", "The model failed.")]
    [InlineData("the hub's", TopicRefusals.SignedOut)]
    public async Task ATurnRefused_SaysItsErrorAndThenItsEnd_Once(string refusal, string error)
    {
        var page = await AskedAsync("first");
        (await HubFor(CallerAs("marta", "session-2"), "Marta").EnqueueMessage(TopicId, "second", "c-2", null)).ShouldBeTrue();
        if (refusal == "the hub's")
        {
            _accounts.SignOut("session-2");
            await EndAsync();
        }
        else
        {
            await EndAsync();
            await AgentWasSentAsync("second");
            await RefuseTurnAsync(error);
        }

        await page.Ended;
        Turns(page.Chunks()).ShouldBe(["end", "user: second", $"error: {error}", "end"]);
    }

    [Fact]
    public async Task SteersDrawnTogether_AreAnsweredWithOneEnd_AndARefusalAmongThemIsNoEnd()
    {
        var page = await AskedAsync("first");
        var fran = HubFor(new SignedInCaller());
        foreach (var steer in new[] { "steer one", "steer two" })
        {
            (await fran.EnqueueMessage(TopicId, steer, steer, null)).ShouldBeTrue();
            await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), steer));
            await AgentWasSentAsync(steer);
        }

        await EndAsync();
        await RefuseTurnAsync("you were disabled", TurnKeyOf("steer two"));
        await StreamAsync("one alone", TurnKeyOf("steer one"));
        await EndAsync(TurnKeyOf("steer one"));

        await page.Ended;
        Turns(page.Chunks()).ShouldBe([
            "end", "user: steer one", "user: steer two", "error: you were disabled", "agent: one alone", "end"
        ]);
    }

    [Fact]
    public async Task AStop_EndsTheWire_WithNoTurnsEndSaid()
    {
        var page = await AskedAsync("first");
        await StreamAsync("one, ");
        await Eventually.Until(() => page.Chunks().Count > 0, "the page reads the reply");

        await HubFor(new SignedInCaller()).CancelTopic(TopicId);

        await page.Ended;
        Turns(page.Chunks()).ShouldBe(["agent: one, "]);
    }

    [Fact]
    public async Task AnApprovalAskedInATurn_IsNoEndOfIt()
    {
        var page = await AskedAsync("first");
        var asked = _approvals.RequestApprovalAsync(new RequestApprovalParams
        {
            ConversationId = ConversationId, Requests = [], ApprovalId = Guid.NewGuid().ToString("N")
        });
        await Eventually.Until(() => page.Chunks().Any(c => c.ApprovalRequest is not null), "the approval is asked");
        page.Chunks().ShouldAllBe(c => !c.IsComplete);

        await HubFor(new SignedInCaller()).CancelTopic(TopicId);
        await page.Ended;
        asked.IsCompleted.ShouldBeFalse();
    }

    // A stop reaches no fire's turn at the agent, so one cut before its first word says it later, while another's is
    // awaited: the hub counted those announced, took it for that one's, and the one announced was the one refused.
    [Fact]
    public async Task AFireStoppedBeforeItsFirstWord_SaysNothing_InTheNextOnesPlace()
    {
        await FireAsync("water the plants", "stopped");
        await HubFor(new SignedInCaller()).CancelTopic(TopicId);
        await FireAsync("summarize my mail", "next");
        var state = _streamService.GetStreamState(TopicId)!;
        var page = Read(HubFor(new SignedInCaller()).ResumeStreamFrom(TopicId, StreamSeen.Of(state), CancellationToken.None));

        await StreamAsync("the plants", "stopped", agentInitiated: true);
        await EndAsync("stopped", agentInitiated: true);
        await StreamAsync("no mail", "next", agentInitiated: true);
        await EndAsync("next", agentInitiated: true);

        await page.Ended;
        Turns([.. state.BufferedMessages, .. page.Chunks()]).ShouldBe(["announced: summarize my mail", "fire agent: no mail", "fire end"]);
    }

    // The end is in the state a page reads or on the wire it then opens, never in both and never in neither.
    [Theory]
    [InlineData("before the end")]
    [InlineData("after it")]
    public async Task APageBackOnTheStream_IsToldOfATurnsEndOnce(string read)
    {
        await AskedAsync("first");
        await FireAsync("water the plants");
        await StreamAsync("one, ");
        var state = _streamService.GetStreamState(TopicId)!;
        await StreamAsync("two", messageId: "one, ");
        await EndAsync();
        state = read == "after it" ? _streamService.GetStreamState(TopicId)! : state;

        var page = Read(HubFor(new SignedInCaller()).ResumeStreamFrom(TopicId, StreamSeen.Of(state), CancellationToken.None));
        await StreamAsync("the plants", agentInitiated: true);
        await EndAsync(agentInitiated: true);

        await page.Ended;
        Turns([.. state.BufferedMessages, .. page.Chunks()]).ShouldBe(read == "after it"
            ? ["user: first", "announced: water the plants", "agent: one, two", "end", "fire agent: the plants", "fire end"]
            : ["user: first", "announced: water the plants", "agent: one, ", "agent: two", "end", "fire agent: the plants", "fire end"]);
    }

    // Asked by its person, and followed as their page follows it: from the state that holds the message.
    private async Task<Wire> AskedAsync(string words)
    {
        var fran = HubFor(new SignedInCaller());
        await fran.SendTurn(new TurnRequest(TopicId, $"sent-{words}", words)).FirstAsync();
        await AgentWasSentAsync(words);
        var state = (await fran.GetStreamState(TopicId))!;
        return Read(fran.ResumeStreamFrom(TopicId, StreamSeen.Of(state), CancellationToken.None));
    }

    // As the agent announces a fire delivered into the conversation.
    private async Task FireAsync(string prompt, string? turnKey = null)
    {
        await using var services = ToolServices();
        await CreateConversationTool.McpRun(
            "jack", "", "scheduler", services, initialPrompt: prompt, existingConversationId: ConversationId, turnKey: turnKey);
    }

    private Task EndAsync(string? turnKey = null, bool? agentInitiated = null) =>
        _streamService.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = ConversationId, Content = "", ContentType = ReplyContentType.StreamComplete, IsComplete = true,
            TurnKey = turnKey, AgentInitiated = agentInitiated
        });

    // What a page makes of each chunk: "announced" is a message nobody sent here, "end" a turn's, "fire" a service's.
    private static IReadOnlyList<string> Turns(IEnumerable<ChatStreamMessage> chunks) =>
    [
        .. chunks.Select(c => (c.AgentInitiated ? "fire " : "") + (
            c.UserMessage is { CorrelationId: null } ? $"announced: {c.Content}"
            : c.UserMessage is not null ? $"user: {c.Content}"
            : c.Error is not null ? $"error: {c.Error}"
            : c.IsComplete ? "end"
            : $"agent: {c.Content}"))
    ];
}