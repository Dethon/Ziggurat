using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.AgentSettings;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;

namespace WebChat.Client.Services.Streaming;

// Hands a person's turn to the hub and does what its answer says. The hub alone decides whether a turn starts, waits
// behind the reply running or is refused; its reply is followed as any page follows one (IStreamResumeService), and
// no part of the send waits for it.
public sealed class TurnSender(
    IChatMessagingService messagingService,
    IChatSessionService sessionService,
    IStreamResumeService replies,
    SendHold hold,
    IDispatcher dispatcher,
    TopicStreams topicStreams,
    TopicsStore topicsStore,
    MessagesStore messagesStore,
    AgentSettingsStore agentSettingsStore,
    ComposerStore composerStore,
    UserIdentityStore identityStore,
    ILogger<TurnSender> logger)
{
    private readonly SendOrder _order = new();

    // The next turn's place in its conversation, for a caller with something to wait for before it can send it.
    public SendOrder.Place TakePlace(string topicId) => _order.Take(topicId);

    // attachments: null for what the composer holds, which leaves it with the words; a retry brings its own, and the
    // composer's then wait for their own send.
    public async Task SendAsync(
        SendOrder.Place place, StoredTopic topic, string words, IReadOnlyList<AttachmentReference>? attachments = null,
        bool spoken = false)
    {
        IReadOnlyList<ComposerAttachment> leaving =
            attachments is null ? ComposerSelectors.Ready(composerStore.State.For(topic.TopicId)) : [];
        var files = attachments ?? ComposerSelectors.References(leaving);
        var message = MessageSent.Of(topic.TopicId, words, identityStore.State.SignedIn?.UserId, files);

        // Behind a reply running, or a turn whose answer is not in, it most likely waits in the queue: drawn now it
        // would cut the reply in two.
        var drawn = place.Before.IsCompleted && !topicStreams.Snapshot(topic.TopicId).IsShown;
        dispatcher.Dispatch<IAction>(drawn ? message : new MessageQueued(topic.TopicId, message.SentAs));

        // By local id, so a file picked meanwhile stays in the composer.
        if (leaving.Count > 0)
        {
            dispatcher.Dispatch(new ClearAttachments(topic.TopicId, [.. leaving.Select(a => a.LocalId)]));
        }

        var turn = new TurnRequest(topic.TopicId, message.SentAs, words, PickOf(topic), files, Spoken: spoken);
        await place.Before;
        await SendAsync(topic, message, drawn, turn);
    }

    // A reroll: the message the conversation ends on (rerunOf, its entry id) answered again, on the model asked for or
    // the conversation's own. The message is shown already, so nothing is drawn.
    public Task RerunAsync(
        StoredTopic topic, string message, string rerunOf, AgentConfigPatch? configPatch,
        IReadOnlyList<AttachmentReference> attachments) =>
        AskAgainAsync(topic, new TurnRequest(
            topic.TopicId, NewId(), message, configPatch ?? PickOf(topic), attachments, rerunOf));

    // Continue: the cut-off last reply carried on. Its ask is hidden.
    public Task ContinueAsync(StoredTopic topic) =>
        AskAgainAsync(topic, new TurnRequest(
            topic.TopicId, NewId(), ConfigPatch: PickOf(topic), Continuation: true));

    private async Task SendAsync(StoredTopic topic, MessageSent message, bool drawn, TurnRequest turn)
    {
        var asWritten = messagesStore.State.For(topic.TopicId).Revision;
        Answer answer;
        try
        {
            answer = await AskAsync(topic, turn, waiting: drawn ? null : turn.Message);
        }
        catch
        {
            GiveBack(turn);
            throw;
        }

        // An answer lost was the connection's end, and the page reads the conversation on screen again once it is back:
        // whether the message stands there is then what that read says, and the answer is the one to the first asking.
        var receipt = answer.Receipt;
        var readAgain = answer.OneWasLost && messagesStore.State.For(topic.TopicId).Revision != asWritten;
        switch (receipt?.Outcome)
        {
            case SendOutcome.Started:
                if (!drawn && !readAgain)
                {
                    topicStreams.FinalizeCurrent(topic.TopicId);
                    dispatcher.Dispatch(message);
                }

                Follow(topic, receipt);
                break;
            case SendOutcome.Queued:
                dispatcher.Dispatch(new MessageQueued(topic.TopicId, turn.SentAs, turn.Spoken));
                if (drawn && !readAgain)
                {
                    dispatcher.Dispatch(new TakeOffSentMessages(topic.TopicId, [turn.SentAs]));
                }

                Follow(topic, receipt);
                break;
            default:
                dispatcher.Dispatch(new ShowError(receipt?.Refusal ?? NotLiveToast.Message));
                GiveBack(turn, conversationGone: receipt?.Refusal == TopicRefusals.NoSuchConversation);
                break;
        }
    }

    // Nothing of the person's was drawn or typed for a reroll or a Continue, so a refusal has only itself to tell.
    private async Task AskAgainAsync(StoredTopic topic, TurnRequest turn)
    {
        using var place = TakePlace(topic.TopicId);
        await place.Before;

        // Pressed twice, or as another's reply began: the page shows why nothing comes of it.
        if (topicStreams.Snapshot(topic.TopicId).IsShown)
        {
            return;
        }

        var receipt = (await AskAsync(topic, turn)).Receipt;
        if (receipt is null or { Outcome: SendOutcome.Refused })
        {
            dispatcher.Dispatch(new ShowError(receipt?.Refusal ?? NotLiveToast.Message));
            return;
        }

        Follow(topic, receipt);
    }

    private readonly record struct Answer(SendReceipt? Receipt, bool OneWasLost);

    // Asked again under the same id where the connection went before the answer came: a turn the hub has taken it
    // answers as it did then. No receipt when the connection did not come back in time.
    private async Task<Answer> AskAsync(StoredTopic topic, TurnRequest turn, string? waiting = null)
    {
        SendReceipt? receipt = null;
        var asked = 0;
        try
        {
            if (!await askAsync())
            {
                await hold.OutlastAsync(askAsync, waiting);
            }
        }
        catch (HubException refused)
        {
            receipt = SendReceipt.Refused(Helpers.HubRefusal.MessageOf(refused));
        }

        return new Answer(receipt, OneWasLost: asked > 1);

        // A hub that came back from a restart holds no session of this page's. A session it refuses is gone on
        // from: the turn is then refused in the hub's own words.
        async Task<bool> askAsync()
        {
            if (await sessionService.EnsureCurrentAsync(topic) is SessionStart.NotLive)
            {
                return false;
            }

            asked++;
            receipt = (await messagingService.SendTurnAsync(turn)).Value;
            return receipt is not null;
        }
    }

    private void Follow(StoredTopic topic, SendReceipt receipt) =>
        replies.FollowAsync(topic, receipt.Stream).LogFaults(logger, "following a sent turn");

    // Never taken, so its words and files are where they were written, and nowhere else.
    private void GiveBack(TurnRequest turn, bool conversationGone = false)
    {
        dispatcher.Dispatch(new TakeOffSentMessages(turn.TopicId, [turn.SentAs]));
        dispatcher.Dispatch(new WordsGivenBack(turn.TopicId,
            [new ReturnedMessage(turn.SentAs, turn.Message, turn.Attachments ?? [], null, turn.SentAs)], conversationGone));
    }

    // The conversation's pick as this page holds it now: the caller's copy may predate it.
    private AgentConfigPatch? PickOf(StoredTopic topic) =>
        AgentSettingsSelectors.GetConfigPatch(
            agentSettingsStore.State, topicsStore.State.Agents, topic.AgentId,
            topicsStore.State.Find(topic.TopicId) ?? topic);

    private static string NewId() => Guid.NewGuid().ToString("N");
}