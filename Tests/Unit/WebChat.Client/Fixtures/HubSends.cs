using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;

namespace Tests.Unit.WebChat.Client.Fixtures;

// The hub's side of a send as a page meets it: the answer to the send, and the reply on the topic's stream, which
// the page asks after and then follows. The stream's state holds the person's message; every word of the reply is
// on its wire.
public static class HubSends
{
    extension(FakeHubConnection transport)
    {
        public IReadOnlyList<TurnRequest> Sends =>
            [.. transport.Calls.Where(call => call.MethodName == "SendTurn").Select(call => (TurnRequest)call.Arguments[0]!)];

        // Each send starts the next of these replies, on a stream of its own.
        public void StartsSends(params GatedChatStream[] replies) => transport.StartsSends(new Queue<GatedChatStream>(replies).Dequeue);

        public void StartsSends(Func<GatedChatStream> next)
        {
            transport.Answer("SendTurn", args =>
            {
                var turn = (TurnRequest)args[0]!;
                var number = transport.Sends.Count;
                transport.Runs(turn.TopicId, next(), number, turn.Continuation || turn.RerunOf is not null ? [] : [MessageOf(turn)]);
                return new SendReceipt(SendOutcome.Started, Stream: number);
            });
        }

        // A reply running on the topic, as far as `carried` when a page asks.
        public void Runs(string topicId, GatedChatStream reply, long number, params ChatStreamMessage[] carried)
        {
            transport.Answer("GetStreamState", args => (string)args[0]! == topicId && !reply.IsOver
                ? new StreamState(true, carried, carried.LastOrDefault()?.MessageId ?? "", null, null, number)
                : null);
            transport.Answer("ResumeStreamFrom", _ => reply.Chunks());
        }

        // The conversation as the agent kept it, a message sent on this connection under the id it was sent by.
        public void Keeps(params ChatHistoryMessage[] history) =>
            transport.Answer("GetHistoryOutline", _ => (IReadOnlyList<ChatHistoryMessage>)
            [
                .. history.Select(kept => kept with
                {
                    SentAs = kept.Role == "user" ? transport.Sends.LastOrDefault(turn => turn.Message == kept.Content)?.SentAs : null
                })
            ]);

        public void RunsNothing() => transport.Answer("GetStreamState", (StreamState?)null);

        public void QueuesSends(long behind) =>
            transport.Answer("SendTurn", new SendReceipt(SendOutcome.Queued, Stream: behind));

        public void RefusesSends(string refusal) => transport.Answer("SendTurn", SendReceipt.Refused(refusal));
    }

    // The person's message as the hub writes it on the stream when its turn starts.
    public static ChatStreamMessage MessageOf(TurnRequest turn, string sender = "fran") => new()
    {
        Content = turn.Message,
        Attachments = turn.Attachments,
        UserMessage = new UserMessageInfo(sender, DateTimeOffset.UtcNow, "Fran", turn.SentAs)
    };
}