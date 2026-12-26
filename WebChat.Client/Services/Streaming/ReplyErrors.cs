using WebChat.Client.State;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Toast;

namespace WebChat.Client.Services.Streaming;

// What went wrong with a reply, told as a toast and drawn in its conversation.
internal sealed class ReplyErrors(IDispatcher dispatcher)
{
    // sentAs: the send whose own wire said it (ReplyFailed).
    public void Show(string topicId, string error, string? sentAs = null)
    {
        dispatcher.Dispatch(new ShowError(error));
        dispatcher.Dispatch(new ReplyFailed(topicId, error, DateTimeOffset.UtcNow, sentAs));
    }
}