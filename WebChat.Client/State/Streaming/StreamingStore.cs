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
public record ReplyGrew(string TopicId, ChatMessageModel Message) : IAction;

public record StreamCompleted(string TopicId) : IAction;

public record ResetStreamingContent(string TopicId) : IAction;

// The conversation was read once a reply of it ended, and shows what was kept of it: a reply over before this page
// could follow it is on the page from here on, and nowhere before.
public record ReplySettled(string TopicId) : IAction;

// Attachments are normally read from the composer at send time; they ride the action only when
// the caller already knows them and the composer no longer does — a retry of a message that was
// sent, and cleared, before it failed.
public record SendMessage(
    string? TopicId,
    string Message,
    IReadOnlyList<AttachmentReference>? Attachments = null,
    // Said aloud in voice mode: the agent answers it to be heard.
    bool Spoken = false) : IAction;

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
            StreamingByTopic = state.StreamingByTopic.SetItem(a.TopicId, new StreamingContent())
        },

        StreamChunk a => state with
        {
            StreamingByTopic = UpdateStreamingContent(state.StreamingByTopic, a)
        },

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

    private static StreamingState RemoveStreaming(StreamingState state, string topicId)
    {
        return state with
        {
            StreamingTopics = state.StreamingTopics.Remove(topicId),
            StreamingByTopic = state.StreamingByTopic.Remove(topicId)
        };
    }
}