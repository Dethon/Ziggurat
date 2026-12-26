using Domain.DTOs.WebChat;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.Approval;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Question;

namespace WebChat.Client.Services.Streaming;

// Reads one stream of a topic to its end, drawing what each chunk says.
internal sealed class ReplyReader(
    IDispatcher dispatcher,
    MessagesStore messagesStore,
    ReplyErrors errors,
    ReplySettling settling)
{
    public ReplyErrors Errors => errors;
    public ReplySettling Settling => settling;

    // giveBack: for the wire of a send of this page's own, what a refusal of that send is given to.
    public async Task ReadAsync(
        StoredTopic topic,
        IAsyncEnumerable<ChatStreamMessage> chunks,
        StreamLease lease,
        Action<string>? giveBack = null)
    {
        // The stream can come back to a message it left: a tool call's answer comes under its own id
        // between two of the model's messages, a message is closed off when a person's message is
        // drawn and then carries on, and older agents raced tool-call text ahead of words. We keep the
        // message we were writing under its MessageId so a revisit can continue appending, and
        // we route late chunks for an already-committed MessageId through UpdateMessage
        // (merging the bubble in place) instead of a fresh AddMessage that AddMessageWithDedup
        // would drop. This is display state for a message, not state about the topic's stream,
        // so it stays here.
        var stash = new Dictionary<string, ChatMessageModel>();
        var wireLost = false;

        try
        {
            await foreach (var chunk in chunks)
            {
                if (chunk.ApprovalRequest is not null)
                {
                    dispatcher.Dispatch(new ShowApproval(topic.TopicId, chunk.ApprovalRequest));
                    continue;
                }

                // The model's question is a card, no part of the reply: nothing is drawn or closed.
                if (chunk.Question is not null)
                {
                    dispatcher.Dispatch(new ShowQuestion(topic.TopicId, chunk.Question));
                    continue;
                }

                if (chunk is { RefusedSend: true, Error: { } refusal } && giveBack is not null)
                {
                    giveBack(refusal);
                    continue;
                }

                if (chunk.Error is not null)
                {
                    if (!TransientErrorFilter.IsTransientErrorMessage(chunk.Error))
                    {
                        errors.Show(topic.TopicId, chunk.Error);
                    }

                    continue;
                }

                if (chunk.UserMessage is not null)
                {
                    DrawPersonsMessage(topic.TopicId, chunk.ToChatMessageModel(), lease);
                    continue;
                }

                DrawReply(topic.TopicId, chunk, lease, stash);
            }
        }
        catch (HubStreamLostException)
        {
            // The wire, not the reply: nothing is said, and the reply is left in flight below.
            wireLost = true;
        }
        catch (Exception ex) when (!TransientErrorFilter.IsTransientException(ex))
        {
            errors.Show(topic.TopicId, ex.Message);
        }
        catch
        {
            // Transient errors silently ignored - reconnection handles recovery
        }
        finally
        {
            if (wireLost)
            {
                // Not an ending: the reply goes on at the hub, and waits here for the resume that
                // becoming live again brings, which settles it when it ends.
                lease.LoseWire(topic);
            }
            else
            {
                // The single ending. A lease that no longer holds the topic — because the stop
                // button or a delete already ended this stream — changes nothing here.
                lease.Complete();

                // Not awaited: ending this reader waits on nothing the next turn does not need.
                _ = settling.SettleAsync(topic);
            }
        }
    }

    // A person's message closes off the assistant content written so far; what follows it is mostly a new
    // response, and the rest of the same one where the message came in beside a reply still being written (a
    // fire's). One the page shows already (its own send, or a message the stream's state drew before the wire
    // opened with it again) is no new message, and closes nothing: taking it as one cut the reply shown so far
    // from the rest of it.
    private void DrawPersonsMessage(string topicId, ChatMessageModel said, StreamLease lease)
    {
        if (messagesStore.State.For(topicId).ShowsPersonsMessage(said))
        {
            return;
        }

        lease.CloseOffBubble();
        dispatcher.Dispatch(new PersonsMessageStreamed(topicId, said));
    }

    private void DrawReply(string topicId, ChatStreamMessage chunk, StreamLease lease, Dictionary<string, ChatMessageModel> stash)
    {
        // A chunk with nothing this page draws and no id (a kind from after this page) is no
        // message: read as one, it closed the message being written, whose rest then replaced
        // what it had said.
        if (chunk is { MessageId: null, IsComplete: false, Tools: null or [] }
            && string.IsNullOrEmpty(chunk.Content) && string.IsNullOrEmpty(chunk.Reasoning))
        {
            return;
        }

        var currentMessageId = lease.CurrentMessageId;
        if (chunk.MessageId != currentMessageId && currentMessageId is not null)
        {
            var finished = lease.StartMessage(chunk.MessageId, Resumed(topicId, stash, chunk.MessageId));
            if (finished is not null)
            {
                stash[currentMessageId] = finished;
            }
        }

        var messageId = chunk.MessageId ?? lease.CurrentMessageId;
        var committed = messagesStore.State.For(topicId).Shows(messageId);

        // For an already-committed MessageId revisited mid-stream, update its bubble in
        // place; the live streaming buffer is only used for the current uncommitted
        // accumulator, preserving the single-live-bubble look in the contiguous case.
        var append = committed
            ? lease.AppendToCommittedMessage(chunk)
            : lease.Append(chunk);

        if (!append.IsNew)
        {
            return;
        }

        if (committed)
        {
            dispatcher.Dispatch(new UpdateMessage(topicId, messageId!, append.Message));
        }
    }

    // What a message the stream comes back to already holds: as this reader last wrote it, else as the page
    // drew it before this reader began (a resume's rebuild, a reload mid-turn). A turn's tool answers all come
    // under one id, so started afresh, each new answer would replace every earlier one.
    private ChatMessageModel? Resumed(string topicId, Dictionary<string, ChatMessageModel> stash, string? messageId) =>
        messageId is null ? null
        : stash.GetValueOrDefault(messageId)
          ?? (messagesStore.State.For(topicId).Shows(messageId)
              ? messagesStore.State.MessagesByTopic.GetValueOrDefault(topicId, []).LastOrDefault(m => m.MessageId == messageId)
              : null);
}