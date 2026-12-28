using System.Collections.Immutable;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using WebChat.Client.Models;

namespace WebChat.Client.State.Streaming;

public record StreamStarted(string TopicId) : IAction;

// The hub pushed a stream's start, numbered among the topic's. StreamResumeEffect follows it; nothing else
// should react to it.
public record RemoteStreamStarted(string TopicId, long? Stream = null) : IAction;

public record StreamChunk(
    string TopicId,
    string? Content,
    string? Reasoning,
    IReadOnlyList<ToolCallStep>? Tools,
    string? MessageId) : IAction;

// A message of a reply said more, whole as far as it has got and wherever it is drawn: the live buffer
// (StreamChunk) holds one only while the page has none for it. TopicStreams tells it once each time, and again
// for each message of a reply taken up after an interruption, for whoever follows a reply rather than draws it.
// AgentInitiated: the reply is a service's turn's (a schedule's, a watch's), which may run beside a person's.
public record ReplyGrew(string TopicId, ChatMessageModel Message, bool AgentInitiated) : IAction;

// A message was written on the topic's stream, shown already or not, and what answers it follows: the next turn, or
// one beside the turn that runs, where a service began it. Told with ReplyGrew and TurnEnded in the stream's order,
// all of them again when it is taken up after an interruption.
public record TurnAsked(string TopicId, ChatMessageModel Message) : IAction
{
    // A person's own send. A service's turn is announced, and a message from another channel is shown, under no send.
    public bool IsSentHere => Message.CorrelationId is not null;

    // The same each time the message is told: its send, or when it was written where no send names it.
    public string Name => Message.CorrelationId ?? $"{Message.Timestamp:O}";
}

// One turn on the topic's stream ended, whatever follows it there. A stop ends the stream and tells no turn's end.
public record TurnEnded(string TopicId, bool AgentInitiated) : IAction;

public record StreamCompleted(string TopicId) : IAction;

public record ResetStreamingContent(string TopicId) : IAction;

// The conversation was read once a reply of it ended, and shows what was kept of it: a reply over before this page
// could follow it is on the page from here on, and nowhere before.
public record ReplySettled(string TopicId) : IAction;

// Attachments are normally read from the composer at send time; they ride the action only when
// the caller already knows them and the composer no longer does — a retry of a message that was
// sent, and cleared, before it failed. RetryOf names that message, whose place this one takes (TurnRequest.RetryOf).
public record SendMessage(
    string? TopicId,
    string Message,
    IReadOnlyList<AttachmentReference>? Attachments = null,
    string? RetryOf = null) : IAction;

// A reroll's turn: the message the conversation ends on (rerunOf, its entry id) answered again, with its
// own files, on the model asked for (none: the topic's own).
public record SendRerun(
    string TopicId,
    string Message,
    IReadOnlyList<AttachmentReference> Attachments,
    string RerunOf,
    AgentConfigPatch? ConfigPatch) : IAction;

// Continue: the topic's cut-off last reply carried on, its ask hidden.
public record ContinueReply(string TopicId) : IAction;

public record CancelStreaming(string TopicId) : IAction;

public sealed class StreamingStore : IDisposable
{
    private readonly Store<StreamingState> _store;

    public StreamingStore(Dispatcher dispatcher)
    {
        _store = new Store<StreamingState>(StreamingState.Initial);

        dispatcher.RegisterCatchAll(action => _store.Dispatch(action, Reduce));
    }

    public StreamingState State => _store.State;

    public IObservable<StreamingState> StateObservable => _store.StateObservable;

    public void Dispose() => _store.Dispose();

    private static StreamingState Reduce(StreamingState state, IAction action) => action switch
    {
        StreamStarted a => state with
        {
            StreamingTopics = state.StreamingTopics.Add(a.TopicId),
            StreamingByTopic = state.StreamingByTopic.SetItem(a.TopicId, new StreamingContent()),
            TurnsByTopic = state.TurnsByTopic.SetItem(a.TopicId, new RunningTurns())
        },

        StreamChunk a => state with
        {
            StreamingByTopic = UpdateStreamingContent(state.StreamingByTopic, a)
        },

        TurnAsked a => WithTurns(state, a.TopicId, turns => a.IsSentHere
            ? turns with { Persons = true }
            : turns with { Services = turns.Services + 1 }),

        TurnEnded a => WithTurns(state, a.TopicId, turns => a.AgentInitiated
            ? turns with { Services = Math.Max(0, turns.Services - 1) }
            : turns with { Persons = false }),

        StreamCompleted a => RemoveStreaming(state, a.TopicId),

        ResetStreamingContent a => state with
        {
            StreamingByTopic = state.StreamingByTopic.SetItem(a.TopicId, new StreamingContent())
        },

        _ => state
    };

    private static ImmutableDictionary<string, StreamingContent> UpdateStreamingContent(
        ImmutableDictionary<string, StreamingContent> streamingByTopic,
        StreamChunk chunk)
    {
        var existing = streamingByTopic.GetValueOrDefault(chunk.TopicId) ?? new StreamingContent();

        // StreamChunk contains the FULL accumulated content from the service,
        // so we replace (not accumulate) the state
        var updated = existing with
        {
            Content = chunk.Content ?? existing.Content,
            Reasoning = chunk.Reasoning ?? existing.Reasoning,
            Tools = chunk.Tools ?? existing.Tools,
            CurrentMessageId = chunk.MessageId ?? existing.CurrentMessageId
        };

        return streamingByTopic.SetItem(chunk.TopicId, updated);
    }

    private static StreamingState WithTurns(StreamingState state, string topicId, Func<RunningTurns, RunningTurns> change) =>
        state with { TurnsByTopic = state.TurnsByTopic.SetItem(topicId, change(state.TurnsOn(topicId))) };

    private static StreamingState RemoveStreaming(StreamingState state, string topicId)
    {
        return state with
        {
            StreamingTopics = state.StreamingTopics.Remove(topicId),
            StreamingByTopic = state.StreamingByTopic.Remove(topicId),
            TurnsByTopic = state.TurnsByTopic.Remove(topicId)
        };
    }
}