using WebChat.Client.Services.Streaming;
using WebChat.Client.State.Messages;

namespace WebChat.Client.State.Pipeline;

public sealed class MessagePipeline(IDispatcher dispatcher, TopicStreams topicStreams) : IMessagePipeline
{
    public void ResumeFromBuffer(BufferResumeResult result, string topicId)
    {
        dispatcher.Dispatch(new MessagesLoaded(topicId, result.MergedMessages));

        if (!result.StreamingMessage.HasContent)
        {
            return;
        }

        // What the page already shows was stripped from the stream's copy (BufferRebuildUtility), so what is
        // left is what it has not drawn. The resumed stream was opened with this same message as its accumulator, so showing
        // it is the module's to do — this only says that no committed bubble owns it.
        topicStreams.PublishCurrent(topicId);
    }
}