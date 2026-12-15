using Microsoft.JSInterop;
using WebChat.Client.Contracts;

namespace WebChat.Client.Services;

public sealed class ShownNotifications(IJSRuntime jsRuntime) : IShownNotifications
{
    public Task CloseForAsync(string topicId) => CloseAsync([topicId], repliesOnly: false);

    public Task CloseRepliesForAsync(IReadOnlyCollection<string> topicIds) => CloseAsync(topicIds, repliesOnly: true);

    private async Task CloseAsync(IReadOnlyCollection<string> topicIds, bool repliesOnly) =>
        await jsRuntime.InvokeAsync<int>("pushNotifications.closeFor", topicIds, repliesOnly);
}