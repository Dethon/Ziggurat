using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Toast;

namespace WebChat.Client.Services.Streaming;

// What went wrong with a reply, told as a toast and drawn in its conversation.
internal sealed class ReplyErrors(IDispatcher dispatcher, MessagesStore messagesStore)
{
    public void ShowUnder(string topicId, string? correlationId, string error)
    {
        var shown = messagesStore.State.MessagesByTopic.GetValueOrDefault(topicId, []).ToList();
        var sent = correlationId is null ? -1 : shown.FindLastIndex(m => m.CorrelationId == correlationId);
        if (correlationId is null || sent < 0)
        {
            ShowOnce(topicId, error);
            return;
        }

        dispatcher.Dispatch(new ShowError(error));
        if (shown.ElementAtOrDefault(sent + 1) is { IsError: true } under && under.Content == error)
        {
            return;
        }

        dispatcher.Dispatch(new AddMessageUnder(topicId, correlationId, MessageOf(error)));
    }

    // Once, whichever wire it came on: two readers of one topic can both carry the same answer, and
    // the toast store already keeps one of each.
    public void ShowOnce(string topicId, string error)
    {
        dispatcher.Dispatch(new ShowError(error));
        if (messagesStore.State.MessagesByTopic.GetValueOrDefault(topicId) is { Count: > 0 } shown
            && shown[^1] is { IsError: true } last && last.Content == error)
        {
            return;
        }

        dispatcher.Dispatch(new AddMessage(topicId, MessageOf(error)));
    }

    public static ChatMessageModel MessageOf(string content) => new()
    {
        Role = "assistant",
        Content = content,
        IsError = true,
        Timestamp = DateTimeOffset.UtcNow
    };
}