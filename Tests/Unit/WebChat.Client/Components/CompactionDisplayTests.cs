using Domain.DTOs.WebChat;
using Shouldly;
using WebChat.Client.Components.Chat;

namespace Tests.Unit.WebChat.Client.Components;

// The line a reply's conversation was summarised at says how much less is read from there on, in
// figures short enough to sit in the line.
public sealed class CompactionDisplayTests
{
    [Theory]
    [InlineData(212_480, 31_260, "212k → 31k tokens")]
    [InlineData(1_240_000, 96_500, "1.2M → 97k tokens")]
    [InlineData(999_600, 840, "1M → 840 tokens")]
    public void AWrittenSummary_SaysWhatItReadAsBeforeAndAfter(int before, int after, string said)
    {
        CompactionDisplay.Tokens(new CompactionMark(before, after)).ShouldBe(said);
    }

    [Fact]
    public void ASummaryBeingWritten_SaysNoFigures()
    {
        CompactionDisplay.Tokens(new CompactionMark(212_480)).ShouldBeNull();
    }

    [Fact]
    public void TheWholeOfIt_IsSaidInFull_ForWhoeverAsks()
    {
        CompactionDisplay.Told(new CompactionMark(212_480, 31_260)).ShouldBe(
            "About 212,480 tokens are now read as about 31,260. Nothing was deleted: the summary is read in place of what came before.");
    }
}