using Domain.DTOs;
using Shouldly;

namespace Tests.Unit.Domain.DTOs;

public class CallPreviewTests
{
    private static CallPreview Of(string to, string text, int leftOut = 0) =>
        new("Send?", [new CallPreviewFact("To", to), new CallPreviewFact("Subject", "Lunch")]) { Text = text, LeftOut = leftOut };

    [Fact]
    public void WhatFits_IsWhole()
    {
        var whole = Of("ana@example.com", "Thursday works.");

        var shown = whole.Within(500);

        shown.Facts.ShouldBe(whole.Facts);
        (shown.Text, shown.LeftOut).ShouldBe(("Thursday works.", 0));
    }

    [Fact]
    public void ALongText_IsCut_AndSaysHowMuchIsLeftOut_WithWhatWasAlready()
    {
        var shown = Of("ana@example.com", new string('x', 1000), leftOut: 7).Within(200);

        shown.Facts[0].Value.ShouldBe("ana@example.com");
        shown.LeftOut.ShouldBe(1000 - shown.Text!.Length + 7);
        shown.Text.Length.ShouldBeInRange(100, 200);
    }

    // Whom it goes to before what it says: a name left out has to be told, whatever is not shown.
    [Fact]
    public void ALongFact_TakesTheTextsPlace_AndSaysWhatOfItIsNotShown()
    {
        var shown = Of(new string('a', 300), "Thursday works.").Within(100);

        shown.Facts[0].Value.ShouldEndWith(CallPreview.NotShown(300 - shown.Facts[0].Value.Count(c => c == 'a') + 3));
        shown.Facts[1].Value.ShouldBe(CallPreview.NotShown("Lunch".Length));
        (shown.Text, shown.LeftOut).ShouldBe(("", "Thursday works.".Length));
    }

    // Half of a surrogate pair is no character, and no message a channel would take.
    [Fact]
    public void ACut_IsNeverInsideACharacter()
    {
        var shown = new CallPreview("", []) { Text = "a😀b" }.Within(2);

        (shown.Text, shown.LeftOut).ShouldBe(("a", 3));
    }

    [Fact]
    public void NothingItQuotes_IsInItsOwnName() =>
        $"{Of("ana@example.com", "Thursday")} {new ToolApprovalRequest(null, "t", new Dictionary<string, object?>()) { Shows = Of("ana@example.com", "Thursday") }}"
            .ShouldNotContain("ana");
}