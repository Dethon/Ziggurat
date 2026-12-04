using McpChannelTelegram.Services;
using Shouldly;
using Telegram.Bot;

namespace Tests.Unit.McpChannelTelegram;

public class PrivateChatOfferTests
{
    // An accounts service whose connection was reset could not say which chat is theirs, however
    // HttpClient reports the reset: shown to nobody, never thrown out of the tool.
    [Fact]
    public async Task AnAccountsServiceWhoseConnectionFailsBare_ShowsItToNobody()
    {
        var shown = await PrivateChatOffer.ShowAsync(
            [null!],
            _ => throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset));

        shown.ShouldBeFalse();
    }
}