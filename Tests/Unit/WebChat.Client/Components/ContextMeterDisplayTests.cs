using Domain.DTOs.WebChat;
using Shouldly;
using WebChat.Client.Components.Chat;

namespace Tests.Unit.WebChat.Client.Components;

// What the pill over a conversation says of it at a glance, and what its panel spells out.
public class ContextMeterDisplayTests
{
    [Theory]
    [InlineData(0, "0")]
    [InlineData(999, "999")]
    [InlineData(1_000, "1k")]
    [InlineData(12_400, "12.4k")]
    [InlineData(182_349, "182k")]
    [InlineData(999_499, "999k")]
    [InlineData(999_500, "1M")]
    [InlineData(1_250_000, "1.3M")]
    [InlineData(48_000_000, "48M")]
    public void ACount_IsCutToWhatFitsAPill(long tokens, string shown) =>
        ContextMeterDisplay.Short(tokens).ShouldBe(shown);

    // The pill says what the conversation reads as; one whose own requests were never counted (only
    // its workers', say) has nothing to say there and is not drawn.
    [Fact]
    public void ThePill_SaysWhatTheConversationReadsAs_OrNothing()
    {
        ContextMeterDisplay.Pill(new ConversationUsage(9_000, 300, 0, 3, ContextTokens: 182_349)).ShouldBe("182k");
        ContextMeterDisplay.Pill(new ConversationUsage(9_000, 300, 0, 3)).ShouldBeNull();
        ContextMeterDisplay.Pill(null).ShouldBeNull();
    }

    // How full: against where the conversation is summarised, or with no such size what its model holds.
    [Theory]
    [InlineData(250_000, 500_000, 1_000_000, 0.5)]
    [InlineData(250_000, null, 1_000_000, 0.25)]
    [InlineData(600_000, 500_000, null, 1.0)]
    [InlineData(250_000, null, null, null)]
    [InlineData(null, 500_000, null, null)]
    public void TheMeter_IsTheContextAgainstItsLimit(int? context, int? summarisedAt, int? window, double? filled) =>
        ContextMeterDisplay.Filled(new ConversationUsage(1, 1, null, 1, context, summarisedAt, window)).ShouldBe(filled);

    [Fact]
    public void TheLimit_SaysWhatHappensThere()
    {
        ContextMeterDisplay.Limit(new ConversationUsage(1, 1, null, 1, 250_000, 500_000, 1_000_000))
            .ShouldBe("Summarised at 500k");
        ContextMeterDisplay.Limit(new ConversationUsage(1, 1, null, 1, 250_000, null, 1_000_000))
            .ShouldBe("Model holds 1M");
        ContextMeterDisplay.Limit(new ConversationUsage(1, 1, null, 1, 250_000)).ShouldBeNull();
    }

    [Fact]
    public void ThePanelsFigures_AreWhole_AndWhatNobodySaidIsADash()
    {
        ContextMeterDisplay.Whole(1_234_567).ShouldBe("1,234,567");
        ContextMeterDisplay.Whole(null).ShouldBe("—");
        ContextMeterDisplay.Rate(new ConversationUsage(2_000, 10, 1_500, 2)).ShouldBe("75%");
        ContextMeterDisplay.Rate(new ConversationUsage(3_000, 10, 1_000, 2)).ShouldBe("33%");
        ContextMeterDisplay.Rate(new ConversationUsage(2_000, 10, 0, 2)).ShouldBe("0%");
        ContextMeterDisplay.Rate(new ConversationUsage(2_000, 10, null, 2)).ShouldBe("—");
    }

    [Fact]
    public void TheTotals_SayWhatTheyAreTotalsOf()
    {
        ContextMeterDisplay.Counted(new ConversationUsage(1, 1, null, 1))
            .ShouldBe("Totals over 1 model request: every round of every turn, with summaries and workers.");
        ContextMeterDisplay.Counted(new ConversationUsage(1, 1, null, 1_204))
            .ShouldStartWith("Totals over 1,204 model requests:");
    }

    [Fact]
    public void ThePillsName_SaysItWholeForWhoeverCannotSeeIt()
    {
        ContextMeterDisplay.Title(new ConversationUsage(1, 1, null, 1, 182_349, 500_000))
            .ShouldBe("About 182,349 tokens in context, 36% of where the conversation is summarised");
        ContextMeterDisplay.Title(new ConversationUsage(1, 1, null, 1, 182_349, null, 1_000_000))
            .ShouldBe("About 182,349 tokens in context, 18% of what the model holds");
        ContextMeterDisplay.Title(new ConversationUsage(1, 1, null, 1, 182_349))
            .ShouldBe("About 182,349 tokens in context");
    }
}