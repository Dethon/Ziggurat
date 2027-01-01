using Domain.DTOs;
using Shouldly;

namespace Tests.Unit.Domain.DTOs;

// Which paths of a mount a claim to be asked each time covers. A change to a directory is one to everything in it, so a
// directory holding a covered path is covered too: a rules folder is not emptied by removing the folder above it.
public class AskedEachTimePathsTests
{
    private static readonly AskedEachTimePaths _mail = new(["rules/**", "settings.json"], ["drafts/*/send"]);

    [Theory]
    [InlineData("rules/bank.json", true)]
    [InlineData("rules/a/b.json", true)]
    [InlineData("rules", true)]
    [InlineData("rules/", true)]
    [InlineData("/rules/bank.json", true)]
    [InlineData("Rules/Bank.json", true)]
    [InlineData("", true)]
    [InlineData("settings.json", true)]
    [InlineData("rules-old/bank.json", false)]
    [InlineData("inbox/rules/bank.json", false)]
    [InlineData("settings.json.bak", false)]
    [InlineData("drafts/a/send", false)]
    public void AChange_IsAskedAbout_AtACoveredPathOrADirectoryHoldingOne(string path, bool asked) =>
        _mail.OnChange(path).ShouldBe(asked);

    // Every way a server might read back to the same file.
    [Theory]
    [InlineData("./rules/bank.json")]
    [InlineData("rules//bank.json")]
    [InlineData("drafts/../rules/bank.json")]
    [InlineData("inbox/./../rules/bank.json")]
    [InlineData("../rules/bank.json")]
    public void APathThatGoesRound_IsJudgedByWhereItEnds(string path) => _mail.OnChange(path).ShouldBeTrue();

    [Fact]
    public void APathThatGoesRoundToSomewhereElse_IsNotAskedAbout() =>
        _mail.OnChange("rules/../inbox/a.md").ShouldBeFalse();

    [Theory]
    [InlineData("drafts/lunch/send", true)]
    [InlineData("drafts/x/../lunch/send", true)]
    [InlineData("drafts/lunch", false)]
    [InlineData("drafts/lunch/send/again", false)]
    [InlineData("drafts/lunch/preview", false)]
    [InlineData("drafts/send", false)]
    [InlineData("inbox/lunch/send", false)]
    [InlineData("rules/bank.json", false)]
    public void ARun_IsAskedAbout_AtACoveredActionFile(string path, bool asked) => _mail.OnRun(path).ShouldBe(asked);

    [Theory]
    [InlineData("drafts/lunch", true)]
    [InlineData("", true)]
    [InlineData("drafts/lunch/send", true)]
    [InlineData("drafts/lunch/attachments", false)]
    [InlineData("inbox", false)]
    public void ADirectory_HoldsARunAskedAbout_WhereACoveredActionFileCouldBe(string path, bool holds) =>
        _mail.HoldsRun(path).ShouldBe(holds);
}