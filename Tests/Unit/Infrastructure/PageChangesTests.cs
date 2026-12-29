using Infrastructure.Clients.Browser;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public class PageChangesTests
{
    private static string Told(
        IReadOnlyList<SnapshotNode> before, IReadOnlyList<SnapshotNode> after, string? acted = null,
        string textBefore = "", string textAfter = "") =>
        Between(before, after, textBefore, textAfter).Told("Click", acted);

    private static PageChanges Between(
        IReadOnlyList<SnapshotNode> before, IReadOnlyList<SnapshotNode> after, string textBefore = "", string textAfter = "") =>
        new(new PageReading(new(before), textBefore), new PageReading(new(after), textAfter));

    [Fact]
    public void WhatWentAndWhatCame_AreTold_WithWhatItWasDoneTo()
    {
        Told(
            [new(0, "main"), new(1, "button", "Old") { Ref = 1 }, new(1, "button", "Go") { Ref = 2, State = ["collapsed"] }],
            [new(0, "main"), new(1, "button", "Go") { Ref = 2, State = ["expanded"] }, new(1, "link", "Say \"hi\"") { Ref = 3 }],
            "e-2").ShouldBe(
            """
            [Click]
            [after: - button "Go" [ref=e-2] [expanded]]

            -   - button "Old"
            -   - button "Go" [collapsed]
            +   - button "Go" [ref=e-2] [expanded]
            +   - link "Say \"hi\"" [ref=e-3]
            """);
    }

    // Lines alike are told apart by how many there are: what went at its first place, what came where it stands.
    [Fact]
    public void OfNodesThatReadAlike_AsManyAreToldAsWentOrCame()
    {
        SnapshotNode row(int number) => new(0, "listitem", "Row") { Ref = number };
        SnapshotNode end = new(0, "button", "End") { Ref = 9 };

        Told([row(1), end, row(2), row(3)], [row(1)]).ShouldBe(
            """
            [Click]

            - - listitem "Row"
            - - listitem "Row"
            - - button "End"
            """);
        Told([row(1)], [row(1), end, row(2), row(3)]).ShouldBe(
            """
            [Click]

            + - button "End" [ref=e-9]
            + - listitem "Row" [ref=e-2]
            + - listitem "Row" [ref=e-3]
            """);
    }

    [Fact]
    public void ANumberNotDrawnBeforehand_IsNoChange()
    {
        var changes = Between(
            [new(0, "button", "Buy") { Ref = SnapshotNode.Unnumbered }, new(0, "link", "Docs") { Ref = 1, State = ["expanded"] }],
            [new(0, "button", "Buy") { Ref = 2 }, new(0, "link", "Docs") { Ref = 1, State = ["expanded"] }]);

        changes.None.ShouldBeTrue();
        changes.Told("Hover", null).ShouldBe("[Hover]\n[no visible changes]");
    }

    [Fact]
    public void ANodeThatReadsAsItDidUnderANewNumber_IsToldWithIt_WhereTheOldOneIsGone()
    {
        Told(
            [new(0, "button", "Check") { Ref = 1 }, new(0, "button", "Twice") { Ref = 2 }],
            [new(0, "button", "Check") { Ref = 3 }, new(0, "button", "Twice") { Ref = 2 }]).ShouldBe(
            """
            [Click]

            new refs, in place of the ones these had:
            * - button "Check" [ref=e-3]
            """);

        // Another like it, put first: both of the old ones stand, so none was given a new number.
        Told([new(0, "button", "Twice") { Ref = 2 }], [new(0, "button", "Twice") { Ref = 4 }, new(0, "button", "Twice") { Ref = 2 }])
            .ShouldNotContain("new refs");
    }

    [Fact]
    public void ALongListOfNewNumbers_IsCut_AndSaysWhereTheRestIs()
    {
        IReadOnlyList<SnapshotNode> numbered(int from) =>
            [.. Enumerable.Range(0, 42).Select(i => new SnapshotNode(0, "button", $"No {i}") { Ref = from + i })];

        var lines = Told(numbered(1), numbered(100)).Split('\n');

        lines.Count(line => line.StartsWith("* ")).ShouldBe(40);
        lines[^1].ShouldBe("(and 2 more: web_snapshot lists them)");
    }

    // Every click moves the keyboard: compared with it, a click that did nothing changed two lines.
    [Fact]
    public void TheKeyboardMoving_IsToldApart_AndIsNoChange()
    {
        SnapshotNode name = new(0, "textbox", "Name") { Ref = 1 };
        SnapshotNode city = new(1, "textbox", "City") { Ref = 2, Value = "Madrid", State = ["required"] };

        Told([name with { Focused = true }, city], [name, city with { Focused = true }]).ShouldBe(
            """
            [Click]
            [focus on: - textbox "City" [ref=e-2]: Madrid [required]]
            [no visible changes]
            """);
        // On what was acted on it is said there, and where it already was it is not told again.
        Told([name, city], [name, city with { Focused = true }], "e-2").ShouldBe(
            """
            [Click]
            [after: - textbox "City" [ref=e-2]: Madrid [required] [focused]]
            [no visible changes]
            """);
        Told([name, city with { Focused = true }], [name, city with { Focused = true }], "e-1").ShouldNotContain("focus on");
    }

    // The value is the page's to write, or whoever fills the field: neither moves the keyboard by it.
    [Fact]
    public void AValueThatReadsLikeTheKeyboardsMark_IsAValue()
    {
        SnapshotNode note = new(0, "textbox", "Note") { Ref = 1, Value = "see" };

        Told([note], [note with { Value = "see [focused]" }]).ShouldBe(
            """
            [Click]

            - - textbox "Note": see
            + - textbox "Note" [ref=e-1]: see [focused]
            """);
    }

    [Fact]
    public void WhatItWasDoneTo_IsFoundByItsRef_WhateverThePageWrites() =>
        Told([], [new(0, "textbox", "Path\\") { Ref = 1, Value = "see\" [ref=e-2]" }, new(0, "button", "Go") { Ref = 2 }], "e-2")
            .ShouldContain("[after: - button \"Go\" [ref=e-2]]");

    // Nothing listed is no line, on either side.
    [Fact]
    public void APageThatListsNothing_HasNoLineToLose()
    {
        Told([], [new(0, "button", "Here") { Ref = 1 }]).ShouldBe("[Click]\n\n+ - button \"Here\" [ref=e-1]");
        Told([new(0, "button", "Here") { Ref = 1 }], []).ShouldBe("[Click]\n\n- - button \"Here\"");
        Told([], []).ShouldBe("[Click]\n[no visible changes]");
    }

    [Fact]
    public void WordsThatAppeared_AreTold_UnlessAnAddedNodeIsNamedByThem()
    {
        Told(
            [new(0, "button", "Add") { Ref = 1 }],
            [new(0, "button", "Say \"hi") { Ref = 1 }],
            textBefore: "Total: 12\nAdd",
            textAfter: "  Total: 12\n\nSay \"hi\nhi\nTotal: 12").ShouldBe(
            """
            [Click]

            - - button "Add"
            + - button "Say \"hi" [ref=e-1]
            text appeared:
            > hi
            > Total: 12
            """);
    }

    [Fact]
    public void ManyWords_AreCut_ByTheLineAndByHowMany()
    {
        var lines = Told([], [], textAfter: string.Join('\n', Enumerable.Range(0, 17).Select(i => $"{i}{new string('x', 400)}")))
            .Split('\n');

        lines[2].ShouldBe("text appeared:");
        lines[3].ShouldBe($"> 0{new string('x', 299)}...");
        lines.Count(line => line.StartsWith("> ")).ShouldBe(15);
        lines[^1].ShouldBe("(and 2 more lines: web_browse reads the page)");
    }

    // The page's own words never say that nothing changed.
    [Fact]
    public void AChange_IsOne_WhateverItsLastWordsAre() =>
        Between([], [], textAfter: "[no visible changes]").None.ShouldBeFalse();

    // A frame given up on in one of the two readings was told as all of it come, or all of it gone.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhatIsInAFrameOnlyOneReadingHasOf_NeitherCameNorWent(bool unreadBefore)
    {
        SnapshotNode frame = new(0, "iframe", "Card");
        SnapshotNode pay = new(0, "button", "Pay") { Ref = 1 };
        IReadOnlyList<SnapshotNode> unread = [frame with { Unread = true }, pay];
        IReadOnlyList<SnapshotNode> read = [frame, new(1, "form"), new(2, "textbox", "Number") { Ref = 5 }, pay];
        IReadOnlyList<SnapshotNode> paid(IReadOnlyList<SnapshotNode> nodes) => [.. nodes, new(0, "status", "Paid")];

        var changes = unreadBefore ? Between(unread, read) : Between(read, unread);

        changes.NotCompared.ShouldHaveSingleItem();
        changes.Told("Click", null).ShouldBe(
            """
            [Click]
            [not compared: - iframe "Card", which did not answer in time]
            [no visible changes]
            """);
        // What is around it is told as ever.
        (unreadBefore ? Told(unread, paid(read)) : Told(read, paid(unread))).ShouldBe(
            """
            [Click]
            [not compared: - iframe "Card", which did not answer in time]

            + - status "Paid"
            """);
    }

    // One neither reading has anything of is as it was, and one that was read and empty has been filled.
    [Fact]
    public void AFrameNeitherReadingHasOf_IsNotSpokenOf_AndOneFilledSinceIsToldAsFilled()
    {
        SnapshotNode frame = new(0, "iframe", "Card");

        Told([frame with { Unread = true }], [frame with { Unread = true }]).ShouldBe("[Click]\n[no visible changes]");
        Told([frame], [frame, new(1, "textbox", "Number") { Ref = 5 }]).ShouldBe(
            """
            [Click]

            +   - textbox "Number" [ref=e-5]
            """);
    }
}