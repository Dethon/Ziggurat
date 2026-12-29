using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.AgentSettings;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;

namespace WebChat.Client.Services.Streaming;

// What became of a turn the person asked for. Refused: the hub, or the page, said why. NeverSent: the connection did
// not come back in time to say that it was, or a reply began meanwhile and there was nothing left to ask.
public enum TurnOutcome
{
    Started,
    Queued,
    Refused,
    NeverSent
}

// A person's turn from the press to what became of it: its place among the conversation's turns, the wait for a
// connection that is away, the conversation it opens where it is the first, what the page draws of it, and its words
// given back where it comes to nothing. The hub alone decides whether a turn starts, waits behind the reply running or
// is refused; its reply is followed as any page follows one (IStreamResumeService), and no part of the send waits for it.
//
// Everything a wait could change is settled before the first one, in the call itself: whoever asks says what and where,
// and learns what came of it. None of these throws.
public sealed class TurnSender(
    IChatMessagingService messagingService,
    IChatSessionService sessionService,
    IChatLiveConnection liveConnection,
    IStreamResumeService replies,
    NewConversation newConversation,
    OpenConversation openConversation,
    IDispatcher dispatcher,
    TopicStreams topicStreams,
    TopicsStore topicsStore,
    MessagesStore messagesStore,
    ConnectionStore connectionStore,
    AgentSettingsStore agentSettingsStore,
    ComposerStore composerStore,
    UserIdentityStore identityStore,
    TimeProvider time,
    ILogger<TurnSender> logger)
{
    // The composer of a conversation that is not started yet, for the words that were to start it (WordsGivenBack).
    private const string NotStarted = "";

    private readonly SendOrder _order = new();
    private readonly SendHold _hold = new(liveConnection, dispatcher, time);

    // By topic, the send given back with its answer lost: the hub may have taken it.
    private readonly Dictionary<string, TurnRequest> _unanswered = [];

    // topicId: null for words that start a conversation, with the agent and in the space shown now. attachments: null
    // for what the composer holds, which leaves it with the words; a retry brings its own, and the composer's then wait
    // for their own send. retryOf: the failed message they are said again for (TurnRequest.RetryOf).
    public async Task<TurnOutcome> SendAsync(
        string? topicId, string words, IReadOnlyList<AttachmentReference>? attachments = null, bool spoken = false,
        string? retryOf = null)
    {
        var shown = openConversation.Shown;
        var topic = topicsStore.State.Find(topicId);
        using var place = topicId is null ? null : _order.Take(topicId);
        var files = attachments ?? TakenFromTheComposer(topicId);
        // A Retry is of a message known to have failed, so never the one the hub may have.
        var sentAs = retryOf is null ? UnansweredIdOf(topicId, words, files) : null;
        var turn = new TurnRequest(
            topicId ?? NotStarted, sentAs ?? NewId(), words, Attachments: files, Spoken: spoken,
            RetryOf: retryOf ?? RetryGivenBack(topicId, words, files));
        try
        {
            if (topicId is not null && topic is null)
            {
                return GiveBack(turn, TopicRefusals.NoSuchConversation);
            }

            // Only a send made while the page already knows it is not live waits here: on a live one this costs
            // nothing, not even the probe.
            if (connectionStore.State.Status != ConnectionStatus.Connected
                && !await _hold.OutlastAsync(() => Task.FromResult(true), turn.TopicId, words))
            {
                return GiveBack(turn);
            }

            if (topic is null)
            {
                var start = await newConversation.StartWithWordsAsync(words, shown);
                if (start is not ConversationStart.Started started)
                {
                    return GiveBack(turn, start is ConversationStart.Refused ? TopicRefusals.NoSuchConversation : null);
                }

                topic = started.Topic;
                turn = turn with { TopicId = topic.TopicId };
            }

            using var taken = place ?? _order.Take(topic.TopicId);
            return await SendAsync(taken, topic, turn);
        }
        catch (Exception failed)
        {
            return GiveBack(turn, RefusalIn(failed));
        }
    }

    // A reroll: the message the conversation ends on (rerunOf, its entry id) answered again, on the model asked for or
    // the conversation's own. The message is shown already, so nothing is drawn.
    public Task<TurnOutcome> RerunAsync(
        string topicId, string message, string rerunOf, AgentConfigPatch? configPatch,
        IReadOnlyList<AttachmentReference> attachments) =>
        AskAgainAsync(new TurnRequest(topicId, NewId(), message, configPatch, attachments, rerunOf));

    // Continue: the cut-off last reply carried on. Its ask is hidden.
    public Task<TurnOutcome> ContinueAsync(string topicId) =>
        AskAgainAsync(new TurnRequest(topicId, NewId(), Continuation: true));

    private async Task<TurnOutcome> SendAsync(SendOrder.Place place, StoredTopic topic, TurnRequest turn)
    {
        RenameFromOpeningText(topic, turn.Message);

        // Behind a reply running, or a turn whose answer is not in, it most likely waits in the queue: drawn now it
        // would cut the reply in two. Nor is it drawn onto the device's copy, which a resume replaces whole.
        var message = MessageSent.Of(turn, identityStore.State.SignedIn?.UserId);
        var drawn = place.Before.IsCompleted && !topicStreams.Snapshot(topic.TopicId).IsShown && !shown().IsTheDevicesCopy;
        dispatcher.Dispatch<IAction>(drawn ? message : new MessageQueued(topic.TopicId, turn.SentAs));
        await place.Before;

        var asWritten = shown().Revision;
        var (receipt, oneWasLost) = await AskAsync(topic, turn, waiting: drawn ? null : turn.Message);

        // An answer lost was the connection's end, and the page reads the conversation on screen again once it is back:
        // whether the message stands there is then what that read says, and the answer is the one to the first asking.
        var readAgain = oneWasLost && shown().Revision != asWritten;
        switch (receipt?.Outcome)
        {
            case SendOutcome.Started:
                // Onto the device's copy it is drawn by the resume that follows, with the rest of the conversation.
                if (!drawn && !readAgain && !shown().IsTheDevicesCopy)
                {
                    topicStreams.FinalizeCurrent(topic.TopicId);
                    dispatcher.Dispatch(message);
                }

                Follow(topic, receipt);
                return TurnOutcome.Started;
            case SendOutcome.Queued:
                dispatcher.Dispatch(new MessageQueued(topic.TopicId, turn.SentAs));
                if (drawn && !readAgain)
                {
                    dispatcher.Dispatch(new TakeOffSentMessages(topic.TopicId, [turn.SentAs]));
                }

                Follow(topic, receipt);
                return TurnOutcome.Queued;
            default:
                return GiveBack(turn, receipt?.Refusal);
        }

        PageConversation shown() => messagesStore.State.For(topic.TopicId);
    }

    private async Task<TurnOutcome> AskAgainAsync(TurnRequest turn)
    {
        var known = topicsStore.State.Find(turn.TopicId);
        using var place = _order.Take(turn.TopicId);
        try
        {
            if (known is not { } topic)
            {
                return GiveBack(turn, TopicRefusals.NoSuchConversation);
            }

            await place.Before;

            // Pressed twice, or as another's reply began: the page shows why nothing comes of it.
            if (topicStreams.Snapshot(topic.TopicId).IsShown)
            {
                return TurnOutcome.NeverSent;
            }

            var (receipt, _) = await AskAsync(topic, turn);
            if (receipt is null or { Outcome: SendOutcome.Refused })
            {
                return GiveBack(turn, receipt?.Refusal);
            }

            Follow(topic, receipt);
            return receipt.Outcome is SendOutcome.Queued ? TurnOutcome.Queued : TurnOutcome.Started;
        }
        catch (Exception failed)
        {
            return GiveBack(turn, RefusalIn(failed));
        }
    }

    private readonly record struct Answer(SendReceipt? Receipt, bool OneWasLost);

    // Asked again under the same id where the connection went before the answer came: a turn the hub has taken it
    // answers as it did then. No receipt when the connection did not come back in time.
    private async Task<Answer> AskAsync(StoredTopic topic, TurnRequest turn, string? waiting = null)
    {
        var picked = turn with { ConfigPatch = turn.ConfigPatch ?? PickOf(topic) };
        SendReceipt? receipt = null;
        var asked = 0;
        if (!await askAsync())
        {
            await _hold.OutlastAsync(askAsync, topic.TopicId, waiting);
        }

        if (receipt is null && asked > 0)
        {
            _unanswered[topic.TopicId] = turn;
        }
        else if (_unanswered.GetValueOrDefault(topic.TopicId)?.SentAs == turn.SentAs)
        {
            _unanswered.Remove(topic.TopicId);
        }

        return new Answer(receipt, OneWasLost: asked > 1);

        // A hub that came back from a restart holds no session of this page's. One it refuses is gone on from: the
        // hub answers the turn itself, for a conversation the person no longer sees, or that no longer is.
        async Task<bool> askAsync()
        {
            if (await sessionService.EnsureCurrentAsync(topic) is SessionStart.NotLive)
            {
                return false;
            }

            asked++;
            receipt = (await messagingService.SendTurnAsync(picked)).Value;
            return receipt is not null;
        }
    }

    // The same words and files sent again after they were given back unanswered are the message the hub may have, and
    // go under its id: a hub that took it answers as it did then, instead of running it twice. Not once the page shows
    // that it arrived, when they are said a second time.
    private string? UnansweredIdOf(string? topicId, string words, IReadOnlyList<AttachmentReference>? files) =>
        topicId is not null && _unanswered.GetValueOrDefault(topicId) is { } sent
        && sent.Message == words && IdsOf(sent.Attachments).SequenceEqual(IdsOf(files))
        && messagesStore.State.For(topicId).Messages.All(m => m.CorrelationId != sent.SentAs)
            ? sent.SentAs
            : null;

    // The failed message a retry given back to the composer says again, sent from there as it stood.
    private string? RetryGivenBack(string? topicId, string words, IReadOnlyList<AttachmentReference>? files) =>
        topicId is not null && composerStore.State.RetriesByTopic.GetValueOrDefault(topicId) is { } retry
        && retry.Content == words && IdsOf(retry.Attachments).SequenceEqual(IdsOf(files))
            ? retry.RetryOf
            : null;

    private void Follow(StoredTopic topic, SendReceipt receipt) =>
        replies.FollowAsync(topic, receipt.Stream).LogFaults(logger, "following a sent turn");

    // A turn the hub never took, said why: refusal, or that the hub could not be reached. Its words and files go back
    // where they were written and stay nowhere else; of a reroll or a Continue nothing was drawn or typed. A
    // conversation that is gone has no composer to go back to, and one not started yet still has.
    private TurnOutcome GiveBack(TurnRequest turn, string? refusal = null)
    {
        dispatcher.Dispatch(new ShowError(refusal ?? NotLiveToast.Message));
        if (turn is { RerunOf: null, Continuation: false })
        {
            dispatcher.Dispatch(new TakeOffSentMessages(turn.TopicId, [turn.SentAs]));
            dispatcher.Dispatch(new WordsGivenBack(
                turn.TopicId,
                [new ReturnedMessage(turn.SentAs, turn.Message, turn.Attachments ?? [], null, turn.SentAs, turn.RetryOf)],
                ConversationGone: turn.TopicId != NotStarted && refusal == TopicRefusals.NoSuchConversation));
        }

        return refusal is null ? TurnOutcome.NeverSent : TurnOutcome.Refused;
    }

    // The hub's own words where it refused, and none where nothing was heard from it.
    private string? RefusalIn(Exception failed)
    {
        if (failed is HubException refused)
        {
            return Helpers.HubRefusal.MessageOf(refused);
        }

        logger.LogError(failed, "A turn could not be sent");
        return null;
    }

    // By local id, so a file still on its way, or picked meanwhile, stays in the composer.
    private IReadOnlyList<AttachmentReference>? TakenFromTheComposer(string? topicId)
    {
        var leaving = topicId is null ? [] : ComposerSelectors.Ready(composerStore.State.For(topicId));
        if (leaving.Count > 0)
        {
            dispatcher.Dispatch(new ClearAttachments(topicId!, [.. leaving.Select(a => a.LocalId)]));
        }

        return ComposerSelectors.References(leaving);
    }

    // Picking a file with nothing selected starts the conversation there and then, before a word
    // has been typed, so it is named after the file; a side chat opened with nothing to ask is named for
    // want of anything. The opening message is what the person meant to call it, and it renames the
    // conversation the way the header field does — the stand-in stays only when the message is nothing but
    // files.
    //
    // Bounded to the opening turn by two conditions, not one: the marker is gone the moment the
    // rename lands, and an empty transcript keeps a send that races a history load from renaming
    // a conversation already under way.
    private void RenameFromOpeningText(StoredTopic topic, string words)
    {
        var opening = messagesStore.State.For(topic.TopicId).Messages.Count == 0;
        if (topic.NameIsAStandIn && opening && !string.IsNullOrWhiteSpace(words))
        {
            dispatcher.Dispatch(new RenameTopic(topic.TopicId, NewConversation.NamedAfter(words)));
        }
    }

    // The conversation's pick as this page holds it now: the copy the turn was asked with may predate it.
    private AgentConfigPatch? PickOf(StoredTopic topic) =>
        AgentSettingsSelectors.GetConfigPatch(
            agentSettingsStore.State, topicsStore.State.Agents, topic.AgentId,
            topicsStore.State.Find(topic.TopicId) ?? topic);

    private static IEnumerable<string> IdsOf(IReadOnlyList<AttachmentReference>? files) => files?.Select(f => f.Id) ?? [];

    private static string NewId() => Guid.NewGuid().ToString("N");
}