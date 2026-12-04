using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Shouldly;
using Tests.Unit.McpChannelSignalR.Fixtures;

namespace Tests.Unit.McpChannelSignalR;

public sealed partial class ChatHubQueueTests
{
    [Fact]
    public async Task ARemovedMessage_LeavesTheQueue_AndNeverRuns()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "second", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "third", "c-3", null)).ShouldBeTrue();
        var second = (await fran.GetQueue(TopicId)).Items.First(item => item.Content == "second");

        await fran.RemoveQueued(TopicId, second.Id);

        (await fran.GetQueue(TopicId)).Items.Select(item => item.Content).ShouldBe(["third"]);
        await FinishTurnAsync("answer one");
        await AgentWasSentAsync("third");
        await FinishTurnAsync("answer three");
        await wire.Ended;
        Sent().ShouldBe(["first", "third"]);
        wire.Said().ShouldNotContain("user: second");
    }

    [Fact]
    public async Task AnotherMembersRemove_IsRefused_AndTheMessageStillRuns()
    {
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "second", "c-2", null)).ShouldBeTrue();
        var second = (await marta.GetQueue(TopicId)).Items.ShouldHaveSingleItem();

        var refused = await Should.ThrowAsync<HubException>(() => marta.RemoveQueued(TopicId, second.Id));

        refused.Message.ShouldBe(TopicRefusals.NotTheSenders);
        await FinishTurnAsync("answer one");
        await AgentWasSentAsync("second");
        await FinishTurnAsync("answer two");
        await wire.Ended;
    }

    // Take back is the page's Edit.
    [Fact]
    public async Task ATakenBackMessage_IsHandedBackAsItWasQueued_AndNeverRuns()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        var patch = new AgentConfigPatch { Model = "sees/pictures", ReasoningEffort = "high" };
        (await fran.EnqueueMessage(TopicId, "second", "c-2", patch, [_photo])).ShouldBeTrue();
        var second = (await fran.GetQueue(TopicId)).Items.ShouldHaveSingleItem();

        var taken = await fran.TakeBackQueued(TopicId, second.Id);

        (taken.Id, taken.Content, taken.ConfigPatch).ShouldBe((second.Id, "second", patch));
        taken.Attachments.ShouldBe([_photo]);
        (await fran.GetQueue(TopicId)).Items.ShouldBeEmpty();
        await FinishTurnAsync("answer one");
        await wire.Ended;
        Sent().ShouldBe(["first"]);
    }

    [Fact]
    public async Task AnotherMembersTakeBack_IsRefused()
    {
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "second", "c-2", null)).ShouldBeTrue();
        var second = (await marta.GetQueue(TopicId)).Items.ShouldHaveSingleItem();

        var refused = await Should.ThrowAsync<HubException>(() => marta.TakeBackQueued(TopicId, second.Id));

        refused.Message.ShouldBe(TopicRefusals.NotTheSenders);
        (await fran.GetQueue(TopicId)).Items.ShouldHaveSingleItem().Id.ShouldBe(second.Id);
        await FinishTurnAsync("answer one");
        await AgentWasSentAsync("second");
        await FinishTurnAsync("answer two");
        await wire.Ended;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWithdrawalRacingTheDispatch_EitherWinsOrIsAlreadySent_NeverBoth(bool takingBack)
    {
        var fran = HubFor(new SignedInCaller());
        foreach (var round in Enumerable.Range(1, 10))
        {
            var wire = Read(fran.SendMessage(TopicId, $"first {round}", null, null, null, CancellationToken.None));
            await AgentWasSentAsync($"first {round}");
            (await fran.EnqueueMessage(TopicId, $"raced {round}", null, null)).ShouldBeTrue();
            (await fran.EnqueueMessage(TopicId, $"after {round}", null, null)).ShouldBeTrue();
            var raced = (await fran.GetQueue(TopicId)).Items[0];

            var withdrawing = Task.Run(() => takingBack
                ? fran.TakeBackQueued(TopicId, raced.Id)
                : fran.RemoveQueued(TopicId, raced.Id));
            await Task.WhenAll(withdrawing.ContinueWith(_ => { }), Task.Run(() => FinishTurnAsync($"answer {round}")));

            if (withdrawing.IsCompletedSuccessfully)
            {
                await AgentWasSentAsync($"after {round}");
                await FinishTurnAsync($"answer after {round}");
                await wire.Ended;
                Sent().ShouldNotContain($"raced {round}");
                wire.Said().ShouldNotContain($"user: raced {round}");
            }
            else
            {
                (await Should.ThrowAsync<HubException>(() => withdrawing)).Message.ShouldBe(TopicRefusals.AlreadySent);
                await AgentWasSentAsync($"raced {round}");
                await FinishTurnAsync($"answer raced {round}");
                await AgentWasSentAsync($"after {round}");
                await FinishTurnAsync($"answer after {round}");
                await wire.Ended;
                Sent().Count(sent => sent == $"raced {round}").ShouldBe(1);
            }
        }
    }

    // A taken-back message's composer holds its file now.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task AWithdrawnMessagesUpload_IsDeletedWhenRemoved_AndKeptWhenTakenBack(bool takingBack, bool kept)
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        var photo = await UploadAsync();
        (await fran.EnqueueMessage(TopicId, "look", "c-2", null, [photo])).ShouldBeTrue();
        var queued = (await fran.GetQueue(TopicId)).Items.ShouldHaveSingleItem();

        if (takingBack)
        {
            await fran.TakeBackQueued(TopicId, queued.Id);
        }
        else
        {
            await fran.RemoveQueued(TopicId, queued.Id);
        }

        (_attachmentStore.Find(photo.Id) is not null).ShouldBe(kept);
        await FinishTurnAsync("answer one");
        await wire.Ended;
    }

    // An id is no proof of holding the file: one kept for another conversation is somebody else's.
    [Fact]
    public async Task AQueuedMessageNamingAnotherConversationsFile_IsRefused_AndNotQueued()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        var theirs = await UploadAsync(elsewhere: true);

        var refusal = await Should.ThrowAsync<HubException>(() => fran.EnqueueMessage(TopicId, "look", "c-2", null, [theirs]));

        refusal.Message.ShouldBe(TopicRefusals.NotYourFiles);
        (await fran.GetQueue(TopicId)).Items.ShouldBeEmpty();
        await FinishTurnAsync("answer one");
        await wire.Ended;
        (await SentSoFarAsync()).ShouldBe(["first"]);
    }

    [Fact]
    public async Task ASendNamingAnotherConversationsFile_IsRefused_BeforeAnythingIsEmitted()
    {
        var fran = HubFor(new SignedInCaller());
        var theirs = await UploadAsync(elsewhere: true);

        var wire = Read(fran.SendMessage(TopicId, "look", "c-1", null, [theirs], CancellationToken.None));
        await wire.Ended;

        wire.Said().ShouldBe([$"error: {TopicRefusals.NotYourFiles}"]);
        (await SentSoFarAsync()).ShouldBeEmpty();
    }

    // Other holders: the conversation (a re-run message's files a rewrite put aside) or another queued message.
    [Theory]
    [InlineData("conversation")]
    [InlineData("queue")]
    public async Task ARemovedMessagesUpload_IsKept_WhileSomethingElseHoldsIt(string holder)
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        var photo = await UploadAsync();
        var earlier = new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, "look");
        earlier.SetAttachments([photo]);
        _store.Setup(s => s.GetConversationAsync(new AgentKey(ConversationId, "jack").ToString()))
            .ReturnsAsync(new ConversationHistory(holder == "conversation" ? [earlier] : [], new Dictionary<string, SlotVersions>()));
        (await fran.EnqueueMessage(TopicId, "look", "c-2", null, [photo])).ShouldBeTrue();
        if (holder == "queue")
        {
            (await fran.EnqueueMessage(TopicId, "look again", "c-3", null, [photo])).ShouldBeTrue();
        }

        await fran.RemoveQueued(TopicId, (await fran.GetQueue(TopicId)).Items[0].Id);

        _attachmentStore.Find(photo.Id).ShouldNotBeNull();
        await FinishTurnAsync("answer one");
        if (holder == "queue")
        {
            await AgentWasSentAsync("look again");
            await FinishTurnAsync("answer two");
        }

        await wire.Ended;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWithdrawalOnATopicTheCallerMayNotSee_IsAnsweredAsForNoSuchConversation(bool takingBack)
    {
        GivenTheTopic(owner: "fran", shared: false);
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "second", "c-2", null)).ShouldBeTrue();
        var second = (await fran.GetQueue(TopicId)).Items.ShouldHaveSingleItem();

        var refused = await Should.ThrowAsync<HubException>(() => takingBack
            ? marta.TakeBackQueued(TopicId, second.Id)
            : marta.RemoveQueued(TopicId, second.Id));

        refused.Message.ShouldBe(TopicRefusals.NoSuchConversation);
        await FinishTurnAsync("answer one");
        await AgentWasSentAsync("second");
        await FinishTurnAsync("answer two");
        await wire.Ended;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWithdrawal_IsToldToTheTopicsAudience(bool takingBack)
    {
        GivenTheTopic(owner: "fran", shared: true);
        var told = TellsOfTheQueue();
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "second", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "third", "c-3", null)).ShouldBeTrue();
        var second = (await fran.GetQueue(TopicId)).Items[0];

        if (takingBack)
        {
            await fran.TakeBackQueued(TopicId, second.Id);
        }
        else
        {
            await fran.RemoveQueued(TopicId, second.Id);
        }

        Latest(told).Items.Select(item => item.Content).ShouldBe(["third"]);
        await FinishTurnAsync("answer one");
        await AgentWasSentAsync("third");
        await FinishTurnAsync("answer three");
        await wire.Ended;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWithdrawalAfterTheTurnStarted_IsAlreadySent_AndKeepsTheFiles(bool takingBack)
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        var photo = await UploadAsync();
        (await fran.EnqueueMessage(TopicId, "look", "c-2", null, [photo])).ShouldBeTrue();
        var queued = (await fran.GetQueue(TopicId)).Items.ShouldHaveSingleItem();
        await FinishTurnAsync("answer one");
        await AgentWasSentAsync("look");

        var refused = await Should.ThrowAsync<HubException>(() => takingBack
            ? fran.TakeBackQueued(TopicId, queued.Id)
            : fran.RemoveQueued(TopicId, queued.Id));

        refused.Message.ShouldBe(TopicRefusals.AlreadySent);
        _attachmentStore.Find(photo.Id).ShouldNotBeNull();
        await FinishTurnAsync("answer two");
        await wire.Ended;
    }

    // The message left the queue once taken: a failed push must not lose its words or fail the removal.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWithdrawalThatWon_IsAnswered_EvenWhenTellingTheTopicFails(bool takingBack)
    {
        GivenTheTopic(owner: "fran", shared: true);
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "second", "c-2", null)).ShouldBeTrue();
        var second = (await fran.GetQueue(TopicId)).Items.ShouldHaveSingleItem();
        _sender.Setup(s => s.SendToGroupAsync(
                It.IsAny<string>(), "OnQueueChanged", It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("the backplane is down"));

        if (takingBack)
        {
            (await fran.TakeBackQueued(TopicId, second.Id)).Content.ShouldBe("second");
        }
        else
        {
            await fran.RemoveQueued(TopicId, second.Id);
        }

        (await fran.GetQueue(TopicId)).Items.ShouldBeEmpty();
        await FinishTurnAsync("answer one");
        await wire.Ended;
    }

    // Whether the conversation still names the file is unknown: it is left for the sweep, not deleted.
    [Fact]
    public async Task ARemovalWhoseConversationCannotBeRead_StillRemoves_AndDeletesNothing()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        var photo = await UploadAsync();
        (await fran.EnqueueMessage(TopicId, "look", "c-2", null, [photo])).ShouldBeTrue();
        _store.Setup(s => s.GetConversationAsync(It.IsAny<string>())).ThrowsAsync(new IOException("redis is away"));

        await fran.RemoveQueued(TopicId, (await fran.GetQueue(TopicId)).Items.ShouldHaveSingleItem().Id);

        (await fran.GetQueue(TopicId)).Items.ShouldBeEmpty();
        _attachmentStore.Find(photo.Id).ShouldNotBeNull();
        await FinishTurnAsync("answer one");
        await wire.Ended;
        Sent().ShouldBe(["first"]);
    }
}