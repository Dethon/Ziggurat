using Domain.DTOs.WebChat;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.Services;

public sealed class ConversationReadsTests : IDisposable
{
    private static readonly ChatHistoryMessage _hola = new(null, "user", "hola", null, null, EntryId: "e1");
    private static readonly ChatHistoryMessage _buenas = new("m1", "assistant", "buenas", null, null, EntryId: "e2");

    private readonly Dispatcher _dispatcher = new();
    private readonly TopicsStore _topicsStore;
    private readonly MessagesStore _messagesStore;
    private readonly FakeTopicService _topicService = new();
    private readonly FakePageVisibility _pageVisibility = new();
    private readonly ConversationReads _reads;
    private readonly StoredTopic _topic = new() { TopicId = "t", AgentId = "jonas", ChatId = 7, ThreadId = 8 };

    public ConversationReadsTests()
    {
        _topicsStore = new TopicsStore(_dispatcher);
        _messagesStore = new MessagesStore(_dispatcher);
        _reads = new ConversationReads(
            _dispatcher, _topicService, _topicsStore, _messagesStore, _pageVisibility, NullLogger<ConversationReads>.Instance);
        _dispatcher.Dispatch(new AddTopic(_topic));
    }

    public void Dispose()
    {
        _topicsStore.Dispose();
        _messagesStore.Dispose();
    }

    private IReadOnlyList<string> Shown => [.. _messagesStore.State.MessagesByTopic.GetValueOrDefault("t", []).Select(m => m.Content)];

    private void Drawn(params ChatHistoryMessage[] history) => _dispatcher.Dispatch(MessagesLoaded.Of("t", history));

    private void Kept(params ChatHistoryMessage[] history) => _topicService.SetHistory(7, 8, history);

    private void Sent(string words) => _dispatcher.Dispatch(MessageSent.Of(new TurnRequest("t", $"send-{words}", words), "fran"));

    private void TheirsStreamed(string words) => _dispatcher.Dispatch(new PersonsMessageStreamed("t",
        new ChatMessageModel { Role = "user", Content = words, SenderId = "ana", CorrelationId = $"theirs-{words}" }));

    private void Written(string words, string messageId) => _dispatcher.Dispatch(
        new ReplyWritten("t", new ChatMessageModel { Role = "assistant", Content = words, MessageId = messageId }));

    [Fact]
    public async Task RewrittenElsewhere_TheConversationIsShownAsItIsNow()
    {
        Drawn(_hola, _buenas);
        _dispatcher.Dispatch(new ReplyFailed("t", "network down", DateTimeOffset.UtcNow));
        Kept(_hola);

        await _reads.RewrittenElsewhereAsync("t");

        Shown.ShouldBe(["hola"]);
    }

    // A conversation is told rewritten to everyone who may see it, most of whom do not have it on their page.
    [Fact]
    public async Task RewrittenElsewhere_AConversationThePageDoesNotShow_IsNotRead()
    {
        Kept(_hola);

        await _reads.RewrittenElsewhereAsync("t");

        _messagesStore.State.For("t").IsDrawn.ShouldBeFalse();
    }

    // Sent, answered, or stopped before the agent had kept it: the history has none of it yet, and read whole over the page
    // it took it off. What somebody deleted meanwhile goes all the same.
    [Fact]
    public async Task RewrittenElsewhere_WhatThePageDrewAndNoHistoryHoldsYet_StaysUnderIt()
    {
        Drawn(_hola, _buenas);
        Sent("¿y mañana?");
        Written("lluvia", "m2");
        Kept(_hola);

        await _reads.RewrittenElsewhereAsync("t");

        Shown.ShouldBe(["hola", "¿y mañana?", "lluvia"]);
    }

    // Stopped as it thought, or at a call nobody answered: the history keeps the question and nothing of that, so the
    // page never had a name for it, and was left with it under the reply before.
    [Fact]
    public async Task RewrittenElsewhere_WhatAStoppedReplyLeftUnderAQuestionThatIsGone_GoesWithIt()
    {
        var question = new ChatHistoryMessage(null, "user", "¿y mañana?", "ana", null, EntryId: "e3");
        Drawn(_hola, _buenas, question);
        _dispatcher.Dispatch(new ReplyWritten("t", new ChatMessageModel { Role = "assistant", Reasoning = "a ver", MessageId = "m2" }));
        TheirsStreamed("¿y el lunes?");
        Written("sol", "m3");
        Kept(_hola, _buenas);

        await _reads.RewrittenElsewhereAsync("t");

        Shown.ShouldBe(["hola", "buenas", "¿y el lunes?", "sol"]);
    }

    // Asked for again the moment its reply ended, before this page had read what the history calls them.
    [Fact]
    public async Task RewrittenElsewhere_ATurnThePageHadNoNamesFor_GoesByTheOnesTheHubTells()
    {
        Drawn(_hola, _buenas);
        TheirsStreamed("¿y mañana?");
        Written("lluvia", "m2");
        TheirsStreamed("¿y el lunes?");
        Kept(_hola, _buenas);

        await _reads.RewrittenElsewhereAsync("t", ["theirs-¿y mañana?", "m2"]);

        Shown.ShouldBe(["hola", "buenas", "¿y el lunes?"]);
    }

    // Kept while the read was on its way: its reply has the name the history gave it, and is in no earlier read of it.
    [Fact]
    public async Task RewrittenElsewhere_ATurnKeptSinceTheReadWasAskedFor_StaysUnderIt()
    {
        Drawn(_hola, _buenas);
        Kept(_hola);
        _topicService.HistoryGate = new TaskCompletionSource();
        var told = _reads.RewrittenElsewhereAsync("t");
        Sent("¿y mañana?");
        Written("lluvia", "m2");
        _dispatcher.Dispatch(new EntryIdsLearned("t",
        [
            _hola,
            new ChatHistoryMessage(null, "user", "¿y mañana?", "fran", null, EntryId: "e3", SentAs: "send-¿y mañana?"),
            new ChatHistoryMessage("m2", "assistant", "lluvia", null, null, EntryId: "e4")
        ]));

        _topicService.HistoryGate.SetResult();
        await told;

        Shown.ShouldBe(["hola", "¿y mañana?", "lluvia"]);
    }

    // The history draws a turn's calls as steps of the reply they led to.
    [Fact]
    public async Task RewrittenElsewhere_ATurnItHoldsWhole_IsNotDrawnTwice()
    {
        var call = new ToolCallStep { CallId = "c1", Name = "glob" };
        Drawn(_hola, _buenas);
        Sent("busca");
        _dispatcher.Dispatch(new ReplyWritten("t", new ChatMessageModel { Role = "assistant", MessageId = "m2", Tools = [call] }));
        Kept(
            _hola,
            new ChatHistoryMessage(null, "user", "busca", "fran", null, EntryId: "e3", SentAs: "send-busca"),
            new ChatHistoryMessage("m3", "assistant", "a.txt", null, null, EntryId: "e4", Steps: [new TurnStep(Tool: call)]));

        await _reads.RewrittenElsewhereAsync("t");

        _messagesStore.State.MessagesByTopic["t"].Select(m => m.EntryId).ShouldBe(["e1", "e3", "e4"]);
    }

    // A second page opened on a conversation as another deleted from it: its first read was answered from before the
    // delete, and the word of the delete came before that answer (ChatEditsE2ETests, once under load).
    [Fact]
    public async Task AReadOvertakenByARewrite_IsAskedAgainBeforeAnythingIsDrawnOfIt()
    {
        _topicService.HistoryAnswers.Enqueue([_hola, _buenas]);
        Kept(_hola);
        _topicService.HistoryGate = new TaskCompletionSource();
        List<int> drawn = [];
        using var watching = _dispatcher.RegisterHandler<MessagesLoaded>(a => drawn.Add(a.Messages.Count));
        var opening = _reads.OpenedAsync(_topic);
        var resuming = _reads.ForAResumeAsync(_topic);

        await _reads.RewrittenElsewhereAsync("t");
        _topicService.HistoryGate.SetResult();
        await opening;

        drawn.ShouldBe([1]);
        (await resuming).ShouldNotBeNull().ShouldBe([_hola]);
    }

    // The hub refuses a rewrite while a reply runs, somebody else's in a shared conversation too, and what the page then
    // showed was the history alone: the question and the reply running went off it. One it made leaves nothing the history
    // has not, a reply the agent never kept included.
    [Theory]
    [InlineData(true, new[] { "hola" })]
    [InlineData(false, new[] { "hola", "¿y mañana?", "llu" })]
    public async Task ARewriteFromThisPage_LeavesAReplyTheHistoryLacks_OnlyWhereItWasRefused(bool made, string[] shown)
    {
        Drawn(_hola, _buenas);
        TheirsStreamed("¿y mañana?");
        Written("llu", "m2");
        Kept(_hola);

        (await _reads.RewriteAsync(_topic, () => Task.FromResult(made))).ShouldBe(made);

        Shown.ShouldBe(shown);
    }

    [Fact]
    public async Task ARewriteFromThisPage_ATurnSomebodyBeganSince_StaysUnderIt()
    {
        Drawn(_hola, _buenas);
        Kept(_hola);

        await _reads.RewriteAsync(_topic, () =>
        {
            TheirsStreamed("¿y mañana?");
            return Task.FromResult(true);
        });

        Shown.ShouldBe(["hola", "¿y mañana?"]);
    }

    // The stream ended before the agent had kept the turn, so what the page read then named nothing.
    [Fact]
    public async Task AStopSettled_NamesWhatThePageDrew_AndItsRowAndReadMarkAreReadAgain()
    {
        Drawn(_hola, _buenas);
        _dispatcher.Dispatch(new SelectTopic("t"));
        Sent("cuenta");
        Written("Érase ", "m2");
        Kept(_hola, _buenas);
        var refreshed = 0;
        var settled = 0;
        using var a = _dispatcher.RegisterHandler<RefreshTopicList>(_ => refreshed++);
        using var b = _dispatcher.RegisterHandler<ReplySettled>(_ => settled++);

        await _reads.ReplyOverAsync(_topic);
        _messagesStore.State.MessagesByTopic["t"].Select(m => m.EntryId).ShouldBe(["e1", "e2", null, null]);
        Kept(
            _hola, _buenas,
            new ChatHistoryMessage(null, "user", "cuenta", "fran", null, EntryId: "e3", SentAs: "send-cuenta"),
            new ChatHistoryMessage("m2", "assistant", "Érase ", null, null, EntryId: "e4", IsInterrupted: true));
        await _reads.StopSettledAsync("t");

        _messagesStore.State.MessagesByTopic["t"].Select(m => m.EntryId).ShouldBe(["e1", "e2", "e3", "e4"]);
        _messagesStore.State.MessagesByTopic["t"][^1].IsInterrupted.ShouldBeTrue();
        (refreshed, settled, _topicService.MarkedReadTopicIds.Count).ShouldBe((2, 2, 2));
    }

    // Every page listing a shared conversation hears of its stops, and few of them show it.
    [Fact]
    public async Task AStopSettled_InAConversationThePageDoesNotShow_ReadsItsRowAlone()
    {
        Kept(_hola, _buenas);
        var refreshed = 0;
        using var a = _dispatcher.RegisterHandler<RefreshTopicList>(_ => refreshed++);

        await _reads.StopSettledAsync("t");

        (refreshed, _topicService.HistoryReads).ShouldBe((1, 0));
    }

    [Fact]
    public async Task AStopSettled_AsTheConversationIsBeingOpened_IsInWhatThePageDraws()
    {
        _topicService.HistoryAnswers.Enqueue([_hola]);
        Kept(_hola, _buenas);
        _topicService.HistoryGate = new TaskCompletionSource();
        var opening = _reads.OpenedAsync(_topic);

        await _reads.StopSettledAsync("t").WaitAsync(TimeSpan.FromSeconds(5));
        _topicService.HistoryGate.SetResult();
        await opening;

        Shown.ShouldBe(["hola", "buenas"]);
    }

    // Read while nobody is looking, a reply took its badge and its notification from the person's other devices.
    [Fact]
    public async Task AReplyOverOnAPageNobodyLooksAt_IsNamedAndLeftUnread()
    {
        Drawn(_hola);
        _dispatcher.Dispatch(new SelectTopic("t"));
        _pageVisibility.Hidden = true;
        Written("buenas", "m1");
        Kept(_hola, _buenas);

        await _reads.ReplyOverAsync(_topic);

        _messagesStore.State.MessagesByTopic["t"].Select(m => m.EntryId).ShouldBe(["e1", "e2"]);
        _topicService.MarkedReadTopicIds.ShouldBeEmpty();
    }
}