using Domain.DTOs.WebChat;

namespace WebChat.Client.Contracts;

public interface IChatMessagingService
{
    // A person's turn of any kind, answered with what became of it. Not live where the connection went before the
    // answer came as where the call could not be made: either way the page does not know whether the hub took it.
    Task<HubResult<SendReceipt>> SendTurnAsync(TurnRequest turn);

    // Not live is a value here, not something discovered by getting nothing out of an empty sequence. The call comes
    // back with the stream's first chunk (HubStream).
    // seen: what of the stream the page drew from its state, so the wire starts with the rest (StreamSeen).
    Task<HubResult<IAsyncEnumerable<ChatStreamMessage>>> ResumeStreamAsync(string topicId, StreamSeen? seen = null);
    Task<HubResult<StreamState>> GetStreamStateAsync(string topicId);
    Task<HubResult<Nothing>> CancelTopicAsync(string topicId);
    Task<HubResult<QueueChangedNotification>> GetQueueAsync(string topicId);
    Task<HubResult<Nothing>> RemoveQueuedAsync(string topicId, string queuedId);
    Task<HubResult<ReturnedMessage>> TakeBackQueuedAsync(string topicId, string queuedId);
    Task<HubResult<Nothing>> SteerQueuedAsync(string topicId, string queuedId);
    Task<HubResult<IReadOnlyList<ReturnedMessage>>> TakeReturnedAsync(string topicId);
    Task<HubResult<IReadOnlyList<ReturnedMessage>>> TakeUnsharedAsync();
}