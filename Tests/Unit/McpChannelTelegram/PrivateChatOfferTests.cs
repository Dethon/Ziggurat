using McpChannelTelegram.Services;
using Shouldly;

namespace Tests.Unit.McpChannelTelegram;

public class PrivateChatOfferTests
{
    // Which chat is theirs could not be asked just now: shown to nobody, never thrown out of the tool.
    [Fact]
    public async Task WhileTheAccountsServiceCannotBeAsked_ItIsShownToNobody()
    {
        var shown = await PrivateChatOffer.ShowAsync([null!], _ => throw AccountsAway.Failure());

        shown.ShouldBeFalse();
    }
}