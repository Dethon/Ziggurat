using Domain.DTOs.WebChat;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.Approval;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Question;
using WebChat.Client.State.Toast;

namespace WebChat.Client.Services.Streaming;

// Reads one stream of a topic to its end, drawing what each chunk says.
internal sealed class ReplyReader(
    IDispatcher dispatcher,
    MessagesStore messagesStore,
    ConversationReads reads)
{
    // True when another reply started on the topic meanwhile, which nobody follows yet (StreamLease.Complete).
    public async Task<bool> ReadAsync(StoredTopic topic, IAsyncEnumerable<ChatStreamMessage> chunks, StreamLease lease)
    {
        var wireLost = false;
        var startedSince = false;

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

                if (chunk.Error is not null)
                {
                    if (!TransientErrorFilter.IsTransientErrorMessage(chunk.Error))
                    {
                        Tell(topic.TopicId, chunk.Error, chunk.AgentInitiated);
                    }

                    continue;
                }

                if (chunk.UserMessage is not null)
                {
                    DrawPersonsMessage(topic.TopicId, chunk.ToChatMessageModel(), lease);
                    continue;
                }

                lease.Append(chunk);
            }
        }
        catch (HubStreamLostException)
        {
            // The wire, not the reply: nothing is said, and the reply is left in flight below.
            wireLost = true;
        }
        catch (Exception ex) when (!TransientErrorFilter.IsTransientException(ex))
        {
            Tell(topic.TopicId, ex.Message, agentInitiated: false);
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
                startedSince = lease.Complete();

                // Not awaited: ending this reader waits on nothing the next turn does not need.
                _ = reads.ReplyOverAsync(topic);
            }
        }

        return startedSince;
    }

    // What went wrong with a reply, told as a toast and drawn in its conversation.
    private void Tell(string topicId, string error, bool agentInitiated)
    {
        dispatcher.Dispatch(new ShowError(error));
        dispatcher.Dispatch(new ReplyFailed(topicId, error, DateTimeOffset.UtcNow, agentInitiated));
    }

    // A person's message closes off the assistant content written so far; what follows it is mostly a new
    // response, and the rest of the same one where the message came in beside a reply still being written (a
    // fire's). One the page shows already (its own send, or a message the stream's state drew before the wire
    // opened with it again) is no new message, and closes nothing: taking it as one cut the reply shown so far
    // from the rest of it. Its turn is told either way.
    private void DrawPersonsMessage(string topicId, ChatMessageModel said, StreamLease lease)
    {
        if (!messagesStore.State.For(topicId).ShowsPersonsMessage(said))
        {
            lease.CloseOffBubble();
            dispatcher.Dispatch(new PersonsMessageStreamed(topicId, said));
        }

        lease.Asked(said);
    }
}