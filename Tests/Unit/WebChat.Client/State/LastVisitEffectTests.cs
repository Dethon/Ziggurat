using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Components.Chat;
using WebChat.Client.Contracts;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Space;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;
using WebChat.Client.State.Visits;

namespace Tests.Unit.WebChat.Client.State;

// The app opened again draws what it last showed before the hub has said anything, and keeps what the
// hub then says for the next time. What is kept is one person's.
public sealed class LastVisitEffectTests : IDisposable
{
    private readonly Dispatcher _dispatcher = new();
    private readonly TopicsStore _topics;
    private readonly MessagesStore _messages;
    private readonly StreamingStore _streaming;
    private readonly TopicStreams _topicStreams;
    private readonly SpaceStore _space;
    private readonly UserIdentityStore _identity;
    private readonly ConnectionStore _connection;
    private readonly FakeLastVisitStorage _storage = new();
    private readonly FakeOpenTopicMemory _memory = new();
    private readonly FakeLaunchLink _launch = new();
    private readonly FakePageReload _page = new();
    private readonly ArmedClock _time = new();
    private readonly LastVisitEffect _effect;

    public LastVisitEffectTests()
    {
        _topics = new TopicsStore(_dispatcher);
        _messages = new MessagesStore(_dispatcher);
        _streaming = new StreamingStore(_dispatcher);
        _topicStreams = new TopicStreams(_dispatcher, _messages);
        _space = new SpaceStore(_dispatcher);
        _identity = new UserIdentityStore(_dispatcher);
        _connection = new ConnectionStore(_dispatcher);
        _effect = new LastVisitEffect(
            _dispatcher, _topics, _messages, _streaming, _topicStreams, _space, _identity, _connection, _storage, _memory, _launch, _page,
            _time, new RecordingLogger<LastVisitEffect>());
    }

    public void Dispose()
    {
        _effect.Dispose();
        _topics.Dispose();
        _messages.Dispose();
        _streaming.Dispose();
        _space.Dispose();
        _identity.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task TheLastVisit_IsDrawnBeforeTheHubAnswersAnything()
    {
        Keep(LastVisits.Of("topic-2", "topic-1", "topic-2"), LastVisits.Kept("topic-2", "where we left it"));

        await _effect.RestoreAsync();

        _identity.State.SignedIn!.UserId.ShouldBe("olga");
        _space.State.SpaceName.ShouldBe("Home");
        _topics.State.Agents.ShouldBe([LastVisits.Agent]);
        _topics.State.SelectedAgentId.ShouldBe("agent-1");
        _topics.State.Topics.Select(t => t.TopicId).ShouldBe(["topic-1", "topic-2"]);
        _topics.State.IsLoading.ShouldBeFalse();
        _topics.State.SelectedTopicId.ShouldBe("topic-2");
        _messages.State.MessagesByTopic["topic-2"].Single().Content.ShouldBe("where we left it");
        _messages.State.RestoredTopics.ShouldContain("topic-2");
        _storage.HandOvers.ShouldBe(1);
    }

    [Fact]
    public async Task WithNothingKept_ThePageStartsAsItAlwaysDid()
    {
        await _effect.RestoreAsync();

        _topics.State.ShouldBe(TopicsState.Initial);
        _identity.State.SignedIn.ShouldBeNull();

        // A screen painted from a visit this client could not read is still handed over to the app.
        _storage.HandOvers.ShouldBe(1);
    }

    // The service worker hands a new client the old client's data after every deploy.
    [Theory]
    [InlineData("{\"version\":0,\"slug\":\"default\"}")]
    [InlineData("not json at all")]
    [InlineData("{\"version\":1}")]
    public async Task WhatThisClientCannotRead_IsNotDrawn(string kept)
    {
        _storage.Kept[LastVisit.KeyOf("default")] = kept;

        await _effect.RestoreAsync();

        _topics.State.ShouldBe(TopicsState.Initial);
    }

    [Fact]
    public async Task AHubThatAnsweredFirst_IsNeverReplacedByTheLastVisit()
    {
        Keep(LastVisits.Of(null, "topic-1"));
        _dispatcher.Dispatch(new SetAgents([LastVisits.Agent with { Name = "Renamed" }]));

        await _effect.RestoreAsync();

        _topics.State.Agents.Single().Name.ShouldBe("Renamed");
        _topics.State.Topics.ShouldBeEmpty();
    }

    // A notification tapped names the conversation to open: the last one is not opened ahead of it.
    [Fact]
    public async Task AnAddressNamingAConversation_DrawsTheListAndOpensNothing()
    {
        Keep(LastVisits.Of("topic-2", "topic-1", "topic-2"), LastVisits.Kept("topic-2", "kept"));
        _launch.Topic = new LaunchTopic("agent-1", "topic-1");

        await _effect.RestoreAsync();

        _topics.State.Topics.Count.ShouldBe(2);
        _topics.State.SelectedTopicId.ShouldBeNull();
        _messages.State.MessagesByTopic.ShouldBeEmpty();
    }

    // Reloaded a moment after it was opened, a conversation has no copy yet. It is still the one the page is on,
    // and says nothing until the hub does.
    [Fact]
    public async Task AConversationTheDeviceDidNotKeep_IsTheOneOpen_WithNothingDrawnOfIt()
    {
        Keep(LastVisits.Of("topic-2", "topic-1", "topic-2"));

        await _effect.RestoreAsync();

        _topics.State.SelectedTopicId.ShouldBe("topic-2");
        _topics.State.SelectionRestored.ShouldBeTrue();
        _messages.State.For("topic-2").IsDrawn.ShouldBeFalse();
    }

    [Fact]
    public async Task SomebodyElseSigningIn_EmptiesTheStorage_AndStartsThePageOver()
    {
        Keep(LastVisits.Of(null, "topic-1"));
        await _effect.RestoreAsync();

        _dispatcher.Dispatch(new SignedIn(new SignedInPerson("fran", "Fran", null, "home", ["member"])));

        await Tests.Eventually.Until(() => _page.Reloads == 1, "the page to start over");
        _storage.Kept.ShouldBeEmpty();
    }

    [Fact]
    public async Task StorageThatIsSomebodyElses_IsEmptiedBeforeAnythingIsWrittenBesideIt()
    {
        _storage.Kept[LastVisitEffect.OwnerKey] = "home/fran";
        _storage.Kept[KeptConversation.KeyOf("topic-9")] = "fran's";

        _dispatcher.Dispatch(new SignedIn(LastVisits.Olga));

        await Tests.Eventually.Until(
            () => _storage.Kept.GetValueOrDefault(LastVisitEffect.OwnerKey) == "home/olga", "the storage to change hands");
        _storage.Kept.Keys.ShouldBe([LastVisitEffect.OwnerKey]);
        _page.Reloads.ShouldBe(0);
    }

    [Fact]
    public async Task AConnectionRefusedForWhoThePersonIs_EmptiesTheStorage()
    {
        Keep(LastVisits.Of(null, "topic-1"));

        _dispatcher.Dispatch(new HubSessionRefused(SignedOut: false));

        await Tests.Eventually.Until(() => _storage.Clears == 1, "the storage to be emptied");
    }

    [Fact]
    public async Task WhatTheHubSaid_IsKeptForTheNextVisit()
    {
        await ALiveVisitAsync();

        await _time.AdvancePastAsync(LastVisitEffect.SaveDelay);
        await Tests.Eventually.Until(
            () => _storage.Kept.ContainsKey(KeptConversation.KeyOf("topic-2")), "the visit to be kept");

        var visit = LastVisitJson.ReadVisit(_storage.Kept[LastVisit.KeyOf("default")])!;
        (visit.Person.UserId, visit.Person.TenantId).ShouldBe(("olga", "home"));
        visit.Person.Roles.ShouldBe(["member"]);
        visit.SpaceName.ShouldBe("Home");
        visit.SelectedAgentId.ShouldBe("agent-1");
        visit.Topics.Select(t => t.TopicId).ShouldBe(["topic-1", "topic-2"]);
        visit.OpenTopicId.ShouldBe("topic-2");
        _storage.ScreenKeptOf.ShouldBe("default");
        LastVisitJson.ReadConversation(_storage.Kept[KeptConversation.KeyOf("topic-2")])!
            .Messages.Single().Content.ShouldBe("hello");
    }

    // The open conversation may stand far down a list only its top was read of. Its topic is what it is opened
    // on again; the others held from down there are no rows, and are not kept as ones.
    [Fact]
    public async Task AnOpenConversationFurtherDownThanTheListWasRead_IsKeptWithTheRowsThatWere()
    {
        await ALiveVisitAsync();
        TopicMetadata begun(string id, int daysAgo) =>
            LastVisits.Topic(id) with { CreatedAt = DateTimeOffset.UnixEpoch.AddDays(-daysAgo) };
        _dispatcher.Dispatch(new TopicsLoaded(
            [.. new[] { begun("topic-1", 1), begun("topic-2", 9), begun("topic-3", 8) }.Select(StoredTopic.FromMetadata)],
            begun("topic-1", 1).Place.ToString()));

        _dispatcher.Dispatch(new PageHidden());

        LastVisit? kept() => LastVisitJson.ReadVisit(_storage.Kept.GetValueOrDefault(LastVisit.KeyOf("default")));
        await Tests.Eventually.Until(() => kept() is not null, "the visit to be kept");
        kept()!.Topics.Select(t => t.TopicId).ShouldBe(["topic-1", "topic-2"]);
        kept()!.OpenTopicId.ShouldBe("topic-2");
    }

    // A reply is half on the live buffer and nowhere else until it ends: left out, the app opened again
    // showed the question with nothing under it, or a reply cut there as if it had ended.
    [Fact]
    public async Task AReplyBeingWritten_IsKeptAsFarAsItGot_AndAsRunning()
    {
        await ALiveVisitAsync();
        var topic = _topics.State.Find("topic-2")!;
        _topicStreams.TryBeginFollowing(topic.TopicId, started: 1);
        _dispatcher.Dispatch(new StreamChunk(topic.TopicId, "half a", null, null, "m-2"));

        _dispatcher.Dispatch(new PageHidden());

        KeptConversation? kept() => LastVisitJson.ReadConversation(_storage.Kept.GetValueOrDefault(KeptConversation.KeyOf("topic-2")));
        await Tests.Eventually.Until(() => kept() is not null, "the conversation to be kept");
        kept()!.Running.ShouldBeTrue();
        kept()!.Messages.Select(m => (m.MessageId, m.Content)).ShouldBe([("m-1", "hello"), ("m-2", "half a")]);

        _topicStreams.End(topic.TopicId);
        _dispatcher.Dispatch(new PageHidden());

        await Tests.Eventually.Until(() => kept() is { Running: false }, "the reply to be kept as over");
    }

    // Drawn in flight, with nobody reading it: whoever asks the hub next takes it up or finds it over.
    [Fact]
    public async Task AReplyLeftHalfWritten_IsDrawnInFlight()
    {
        Keep(LastVisits.Of("topic-2", "topic-1", "topic-2"), LastVisits.Kept("topic-2", "half a") with { Running = true });

        await _effect.RestoreAsync();

        _messages.State.MessagesByTopic["topic-2"].Single().Content.ShouldBe("half a");
        _streaming.State.StreamingTopics.ShouldBe(["topic-2"]);
        _topicStreams.AwaitingTheirWire.Select(t => t.TopicId).ShouldBe(["topic-2"]);
    }

    // A phone promises a page nothing past the moment it is hidden, and the reply read a moment before
    // the app was left is the one to open on: what is waiting to be kept is kept then.
    [Fact]
    public async Task ThePageHidden_KeepsAtOnceWhatWasWaiting()
    {
        await ALiveVisitAsync();

        _dispatcher.Dispatch(new PageHidden());

        await Tests.Eventually.Until(
            () => _storage.Kept.ContainsKey(KeptConversation.KeyOf("topic-2")), "the visit to be kept");
    }

    // Before the connection is live the page holds nothing, or the last visit itself.
    [Fact]
    public async Task APageTheHubHasToldNothing_KeepsNothing()
    {
        Keep(LastVisits.Of(null, "topic-1"));
        var kept = _storage.Kept[LastVisit.KeyOf("default")];
        await _effect.RestoreAsync();
        _dispatcher.Dispatch(new SignedIn(LastVisits.Olga));
        await Tests.Eventually.Until(() => _storage.Kept.ContainsKey(LastVisitEffect.OwnerKey), "the owner to be settled");

        await _time.AdvancePastAsync(LastVisitEffect.SaveDelay);
        await Tests.Eventually.Settle();

        _storage.Kept[LastVisit.KeyOf("default")].ShouldBe(kept);
    }

    // A search's answers are what the person looked at for a moment, not where the app opens.
    [Fact]
    public async Task ASearch_IsNotWhatIsKept()
    {
        await ALiveVisitAsync();
        await _time.AdvancePastAsync(LastVisitEffect.SaveDelay);
        await Tests.Eventually.Until(() => _storage.Kept.ContainsKey(LastVisit.KeyOf("default")), "the visit to be kept");
        var kept = _storage.Kept[LastVisit.KeyOf("default")];

        _dispatcher.Dispatch(new SearchTopics("needle"));
        _dispatcher.Dispatch(new TopicsLoaded([StoredTopic.FromMetadata(LastVisits.Topic("topic-7"))]));
        await _time.AdvancePastAsync(LastVisitEffect.SaveDelay);
        await Tests.Eventually.Settle();

        _storage.Kept[LastVisit.KeyOf("default")].ShouldBe(kept);
    }

    [Fact]
    public void AKeptConversation_ReadsBackAsItWasDrawn()
    {
        var tool = new ToolCallStep { CallId = "c1", Name = "search" };
        var message = new ChatMessageModel
        {
            Role = "assistant",
            Content = "answer",
            Reasoning = "because",
            Steps = [new TurnStep("thinking", tool)],
            Activity = [new ActivityStep(ActivityKind.Tool, null, tool)],
            Versions = new MessageVersions("slot", 1, 2),
            Timestamp = DateTimeOffset.UnixEpoch,
            MessageId = "m-1",
            EntryId = "e-1",
            ToolsCalled = ["search"]
        };

        var read = LastVisitJson.ReadConversation(
            LastVisitJson.Write(new KeptConversation(LastVisit.CurrentVersion, "topic-1", [message])))!;

        var back = read.Messages.Single();
        back.ShouldBe(message with { Steps = back.Steps, Activity = back.Activity, ToolsCalled = back.ToolsCalled });
        back.Steps!.Single().Tool!.Name.ShouldBe("search");
        back.Activity!.Single().Kind.ShouldBe(ActivityKind.Tool);
        back.ToolsCalled.ShouldBe(["search"]);
    }

    private async Task ALiveVisitAsync()
    {
        _dispatcher.Dispatch(new SignedIn(LastVisits.Olga));
        await Tests.Eventually.Until(() => _storage.Kept.ContainsKey(LastVisitEffect.OwnerKey), "the owner to be settled");
        _dispatcher.Dispatch(new ConnectionConnected());
        _dispatcher.Dispatch(new SpaceValidated("default", "Home", "#aa5500"));
        _dispatcher.Dispatch(new SetAgents([LastVisits.Agent]));
        _dispatcher.Dispatch(new SelectAgent("agent-1", Picked: false));
        _dispatcher.Dispatch(new TopicsLoaded(
            [.. LastVisits.Of(null, "topic-1", "topic-2").Topics.Select(StoredTopic.FromMetadata)]));
        _dispatcher.Dispatch(new SelectTopic("topic-2"));
        _dispatcher.Dispatch(new MessagesLoaded(
            "topic-2", [new ChatMessageModel { Role = "assistant", Content = "hello", MessageId = "m-1" }]));
    }

    private void Keep(LastVisit visit, KeptConversation? conversation = null)
    {
        _storage.Kept[LastVisit.KeyOf(visit.Slug)] = LastVisitJson.Write(visit);
        if (conversation is not null)
        {
            _storage.Kept[KeptConversation.KeyOf(conversation.TopicId)] = LastVisitJson.Write(conversation);
        }
    }
}