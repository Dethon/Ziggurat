using System.Text;
using Infrastructure.Clients.Browser;
using McpServerWebSearch.Handoff;
using Shouldly;

namespace Tests.Unit.McpServerWebSearch;

// What the login view's page sends is a stranger's word: a message it did not mean to send is ignored, and the
// view stays open for the next.
public class HandoffInputMessageTests
{
    [Fact]
    public void TypedText_IsRead() =>
        Parse("""{"type":"text","value":"a 😀"}""").ShouldBe(new HandoffInput.Text("a 😀"));

    [Theory]
    [InlineData("""{"type":"text","value":"\ud83d"}""")]
    [InlineData("""{"type":"keydown","key":"\ude00"}""")]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("{")]
    public void AMessageThatIsNoInput_IsIgnored(string json) => Parse(json).ShouldBeNull();

    private static HandoffInput? Parse(string json) => HandoffInputMessage.Parse(Encoding.UTF8.GetBytes(json));
}