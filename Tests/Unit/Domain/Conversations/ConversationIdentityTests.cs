using Domain.Conversations;
using Shouldly;

namespace Tests.Unit.Domain.Conversations;

public class ConversationIdentityTests
{
    // Telegram supergroup chat ids are negative; the spelling must survive them.
    [Fact]
    public void Parse_RoundTripsANegativeChatId()
    {
        var identity = new ConversationIdentity(-1001234567890L, 42L);

        ConversationIdentity.Parse(identity.ConversationId).ShouldBe(identity);
    }

    // An equal thread and chat is the non-forum spelling: there is no thread to address.
    [Fact]
    public void MessageThreadId_IsNothingWhereThreadEqualsChat()
    {
        new ConversationIdentity(100L, 100L).MessageThreadId.ShouldBeNull();
        new ConversationIdentity(100L, 42L).MessageThreadId.ShouldBe(42L);
    }

    [Fact]
    public void ForChat_StoresTheChatIdInTheThreadSlotWhereThereIsNoThread()
    {
        ConversationIdentity.ForChat(100L, 42L).ShouldBe(new ConversationIdentity(100L, 42L));
        ConversationIdentity.ForChat(100L, null).ShouldBe(new ConversationIdentity(100L, 100L));
    }

    // A value that does not parse as a conversation identity is some other channel's address
    // passing through, not a broken identity.
    [Theory]
    [InlineData("kitchen-satellite")]
    [InlineData("eval:301919747930893025:1133305933")]
    [InlineData("560:")]
    [InlineData("560:+7")]
    public void Parse_YieldsNothingForSomeOtherChannelsAddress(string value)
    {
        ConversationIdentity.Parse(value).ShouldBeNull();
    }
}