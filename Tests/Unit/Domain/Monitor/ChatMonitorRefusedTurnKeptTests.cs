using System.Collections.Concurrent;
using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Domain.Monitor;
using Domain.Security;
using Infrastructure.Metrics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Monitor;

// A person's turn refused before it ran is in the conversation all the same, as a failed turn is: their words and
// what they were told, never read by the model, and a retry takes its place. Before they are told, so a page that
// looks once it was told, or never heard, finds it there.
public class ChatMonitorRefusedTurnKeptTests
{
    private const string Household = "fedcba9876543210fedcba9876543210";
    private const string Conversation = "7:42";

    private static readonly Account _fran = new(Household, "0123456789abcdef0123456789abcdef");

    private readonly InMemoryLines _lines = new();
    private readonly ConcurrentQueue<IReadOnlyList<string>> _keptAsTold = new();

    public static TheoryData<string, string> Refusals => new()
    {
        { "suspended", RefusalAnswers.Suspended },
        { "sugary off", RefusalAnswers.SugaryOff },
        { "household unreadable", RefusalAnswers.Unchecked },
        { "no key", RefusalAnswers.WithoutKey },
        { "agent gone", RefusalAnswers.NoAgent },
        { "setup failed", RefusalAnswers.SetupFailed }
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task ATurnRefusedBeforeItRan_IsKeptAsFailed_BeforeItIsTold(string refusal, string told)
    {
        await RunAsync(refusal, Hello());

        _lines.Told.ShouldBe(["failed user: hola", $"failed assistant: {told}"]);
        _keptAsTold.First().ShouldBe(_lines.Told);
    }

    [Fact]
    public async Task ARefusedTurnRetried_AndRefusedAgain_IsKeptOnce()
    {
        await RunAsync("no key", Hello());
        var name = _lines.Line(new AgentKey(Conversation, "jonas").ToString())[0].GetEntryId();

        await RunAsync("suspended", Hello() with { RetryOf = name });

        _lines.Told.ShouldBe(["failed user: hola", $"failed assistant: {RefusalAnswers.Suspended}"]);
        _lines.Line(new AgentKey(Conversation, "jonas").ToString())[0].GetEntryId().ShouldBe(name.ShouldNotBeNull());
    }

    // The reply is still cut off where it was, so it is offered again; asked again, one refusal takes the other's place.
    [Fact]
    public async Task AContinueRefused_LeavesTheReplyToBeCarriedOnStill()
    {
        var key = new AgentKey(Conversation, "jonas").ToString();
        var cutOff = new ChatMessage(ChatRole.Assistant, "Once upon ");
        cutOff.MarkInterrupted();
        await _lines.Store.AppendMessagesAsync(key, [new ChatMessage(ChatRole.User, "un cuento"), cutOff]);
        var asked = Hello() with { Content = Continuation.Instruction, Continuation = true };

        await RunAsync("no key", asked);
        await RunAsync("suspended", asked);

        _lines.Told.ShouldBe(
        [
            "user: un cuento", "assistant: Once upon ",
            $"failed user: {Continuation.Instruction}", $"failed assistant: {RefusalAnswers.Suspended}"
        ]);
        Continuation.CanCarryOn(_lines.Line(key)).ShouldBeTrue();
    }

    // A steer refused while the turn it was sent into still runs has its answer where its turn would have come: kept
    // at once, it stood above the turn it was sent into.
    [Fact]
    public async Task ASteerRefusedWhileATurnRuns_IsKeptAfterThatTurn()
    {
        var model = new ScriptedModel([new TextContent("One")]);
        var finish = model.Hold(0);
        await using var run = await SteeredAndRefusedAsync(model);

        finish();
        await run.FinishAsync();

        run.StoredLine().ShouldBe(["user: first", "assistant: One", "user: and then", $"assistant: {RefusalAnswers.Suspended}"]);
    }

    // The words are in the composer: kept as well, they would be in the conversation twice once sent.
    [Fact]
    public async Task ASteerRefusedWhileATurnRuns_ThenHandedBackByAStop_IsNotKept()
    {
        var model = new ScriptedModel([new TextContent("One")]);
        model.Hold(0);
        await using var run = await SteeredAndRefusedAsync(model);

        run.Stop(returned: ["steer-1"]);
        await run.FinishAsync();

        run.StoredLine().ShouldNotContain(line => line.Contains("and then"));
    }

    private static async Task<ToolLoopRun> SteeredAndRefusedAsync(ScriptedModel model)
    {
        var run = new ToolLoopRun(model, [], households: MonitorTestMocks.Households(ToolLoopRun.Person.TenantId, from: 2));
        run.Send("first");
        await Eventually.Until(() => model.Requests.Count == 1, "the first turn to run");
        run.Send("and then", steer: true, turnKey: "steer-1");
        await run.AdmittedSoFarAsync();
        return run;
    }

    // Whoever sent it may not write there, or could not be shown to.
    [Theory]
    [InlineData("disabled")]
    [InlineData("not verified")]
    [InlineData("another household's conversation")]
    [InlineData("conversation unreadable")]
    public async Task ATurnOfSomebodyWhoMayNotWriteThere_IsToldAndNotKept(string refusal)
    {
        var channel = await RunAsync(refusal, refusal == "not verified" ? Hello() with { Assertion = null } : Hello());

        _lines.Told.ShouldBeEmpty();
        channel.SentReplies.ShouldContain(r => r.ContentType == ReplyContentType.Error);
    }

    // Nobody typed a fire, and an app keeps its own asks.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFireOrAnAppsAsk_Refused_IsNotKept(bool fire)
    {
        await RunAsync("suspended", fire
            ? Hello() with { Origin = new MessageOrigin(MessageOriginKind.Schedule, "s-1"), HouseholdId = Household }
            : Hello(AppChannels.Apps) with { AppTurn = new AppTurn { AppId = "a1b2c3d4", Instructions = "Answer about recipes." } });

        _lines.Told.ShouldBeEmpty();
    }

    private static ChannelMessage Hello(string channel = ChannelIds.SignalR) =>
        MonitorTestMocks.CreateChannelMessage(conversationId: Conversation, content: "hola", channelId: channel, agentId: "jonas") with
        {
            Principal = new Principal(channel, _fran.UserId, _fran),
            Assertion = TestAssertions.Of(_fran, channel),
            TurnKey = "turn-7"
        };

    private async Task<FakeChannelConnection> RunAsync(string refusal, ChannelMessage message)
    {
        var sent = refusal == "sugary off"
            ? message with { ChannelId = ChannelIds.Sugary, Assertion = TestAssertions.Of(_fran, ChannelIds.Sugary) }
            : message;
        var channel = new FakeChannelConnection
        {
            ChannelId = sent.ChannelId,
            HoldReply = _ =>
            {
                _keptAsTold.Enqueue(_lines.Told);
                return Task.CompletedTask;
            }
        };
        channel.WriteUnsigned(sent);
        channel.Complete();

        var topics = Mock.Get(_lines.Store).Setup(s =>
            s.GetTopicByChatIdAndThreadIdAsync("jonas", 7, 42, It.IsAny<CancellationToken>()));
        if (refusal == "conversation unreadable")
        {
            topics.ThrowsAsync(new InvalidOperationException("the store is down"));
        }
        else
        {
            topics.ReturnsAsync(new TopicMetadata("t-1", 7, 42, "jonas", "Kitchen", DateTimeOffset.UtcNow, null,
                TenantId: refusal == "another household's conversation" ? "casa" : Household));
        }

        var factory = MonitorTestMocks.CreateAgentFactory(MonitorTestMocks.CreateAgent());
        factory.Refusal = refusal switch
        {
            "no key" => new HouseholdWithoutKeyException(Household),
            "agent gone" => new AgentNotFoundException("jonas", Household),
            "setup failed" => new InvalidOperationException("the thread store is down"),
            _ => null
        };
        await new ChatMonitor(
            [channel], factory, new ChatThreadResolver(_lines.Store), NoOpMetricsPublisher.Instance, null,
            NullLogger<ChatMonitor>.Instance, MonitorTestMocks.Assertions,
            standing: refusal == "disabled" ? new FakeAccountStanding(_fran) : null,
            agentDefinitions: refusal switch
            {
                "suspended" => MonitorTestMocks.Households(suspended: Household),
                "sugary off" => MonitorTestMocks.Households(suspended: "nobody", features: new FeaturesSection { Sugary = false }),
                "household unreadable" => MonitorTestMocks.UnreadableHouseholds(),
                _ => null
            }).Monitor(CancellationToken.None);
        return channel;
    }
}