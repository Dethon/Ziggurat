using WebChat.Client.Services.Streaming;

namespace WebChat.Client.State.Pipeline;

public interface IMessagePipeline
{
    void ResumeFromBuffer(BufferResumeResult result, string topicId);
}