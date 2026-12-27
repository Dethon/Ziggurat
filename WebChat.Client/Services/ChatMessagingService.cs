using Domain.DTOs.WebChat;
using WebChat.Client.Contracts;

namespace WebChat.Client.Services;

public sealed class ChatMessagingService(IChatLiveConnection liveConnection) : IChatMessagingService
{
    // The hub answers as a stream of one item, which leaves a Stop free to pass it. A stream that ends without
    // that item is a connection closed under it.
    public async Task<HubResult<SendReceipt>> SendTurnAsync(TurnRequest turn)
    {
        var answers = await liveConnection.StreamAsync<SendReceipt>("SendTurn", turn);
        if (answers.IsLive)
        {
            await foreach (var receipt in answers.Value!)
            {
                return HubResult<SendReceipt>.Answered(receipt);
            }
        }

        return HubResult<SendReceipt>.NotLive;
    }

    public Task<HubResult<IAsyncEnumerable<ChatStreamMessage>>> ResumeStreamAsync(string topicId, StreamSeen? seen = null) =>
        liveConnection.StreamAsync<ChatStreamMessage>("ResumeStreamFrom", topicId, seen);

    public Task<HubResult<StreamState>> GetStreamStateAsync(string topicId) =>
        liveConnection.InvokeAsync<StreamState>("GetStreamState", topicId);

    public Task<HubResult<Nothing>> CancelTopicAsync(string topicId) =>
        liveConnection.InvokeAsync("CancelTopic", topicId);

    public Task<HubResult<QueueChangedNotification>> GetQueueAsync(string topicId) =>
        liveConnection.InvokeAsync<QueueChangedNotification>("GetQueue", topicId);

    public Task<HubResult<Nothing>> RemoveQueuedAsync(string topicId, string queuedId) =>
        liveConnection.InvokeAsync("RemoveQueued", topicId, queuedId);

    public Task<HubResult<ReturnedMessage>> TakeBackQueuedAsync(string topicId, string queuedId) =>
        liveConnection.InvokeAsync<ReturnedMessage>("TakeBackQueued", topicId, queuedId);

    public Task<HubResult<Nothing>> SteerQueuedAsync(string topicId, string queuedId) =>
        liveConnection.InvokeAsync("SteerQueued", topicId, queuedId);

    public Task<HubResult<IReadOnlyList<ReturnedMessage>>> TakeReturnedAsync(string topicId) =>
        liveConnection.InvokeAsync<IReadOnlyList<ReturnedMessage>>("TakeReturned", topicId);

    public Task<HubResult<IReadOnlyList<ReturnedMessage>>> TakeUnsharedAsync() =>
        liveConnection.InvokeAsync<IReadOnlyList<ReturnedMessage>>("TakeUnshared");
}