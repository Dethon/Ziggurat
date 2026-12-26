using Infrastructure.Clients.Browser;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public class PageSnapshotTests
{
    private static readonly PageSnapshot _shop = new(
    [
        new(0, "navigation", "Site"),
        new(1, "link", "Home") { Ref = 1 },
        new(1, "link", "Payments") { Ref = 2 },
        new(0, "main"),
        new(1, "form", "Checkout"),
        new(2, "textbox", "Card number") { Ref = 3, State = ["required"] },
        new(2, "button", "Pay now") { Ref = 4 },
        new(1, "iframe", "Booking"),
        new(2, "button", "Reserve") { Ref = 12 }
    ]);

    [Fact]
    public void ANode_IsALine_AsDeepAsItIs()
    {
        var page = new PageSnapshot(
        [
            new(0, "main"),
            new(1, "heading", "Say \"hi\" to C:\\") { State = ["level=1"] },
            new(1, "form", "Checkout"),
            new(2, "textbox", "Card") { Ref = 3, Value = "see \"this\"", State = ["required", "type=tel"], Focused = true },
            new(2, "textbox", "Blank") { Ref = 4, Value = "" },
            new(2, "button") { Ref = 5 }
        ]);

        page.Text.ShouldBe(
            $"""
             - main
               - heading "Say \"hi\" to C:\" [level=1]
               - form "Checkout"
                 - textbox "Card" [ref=e-3]: see "this" [required] [type=tel] [focused]
                 - textbox "Blank" [ref=e-4]:{' '}
                 - button [ref=e-5]
             """);
        page.RefCount.ShouldBe(3);
        PageSnapshot.Empty.Text.ShouldBeEmpty();
    }

    [Fact]
    public void ADocumentInAFrame_IsListedUnderIt()
    {
        var inner = new PageSnapshot([new(0, "iframe"), new(0, "form"), new(1, "button", "Pay") { Ref = 2 }])
            .WithFrames(new Dictionary<int, PageSnapshot> { [0] = new([new(0, "button", "Deeper") { Ref = 3 }]) });

        var page = new PageSnapshot([new(0, "main"), new(1, "iframe", "Card"), new(1, "button", "Back") { Ref = 1 }])
            .WithFrames(new Dictionary<int, PageSnapshot> { [1] = inner });

        page.Text.ShouldBe(
            """
            - main
              - iframe "Card"
                - iframe
                  - button "Deeper" [ref=e-3]
                - form
                  - button "Pay" [ref=e-2]
              - button "Back" [ref=e-1]
            """);
    }

    [Fact]
    public void WhatSaysIt_IsKeptUnderEverythingItSitsIn() =>
        _shop.Saying("pay now").Text.ShouldBe(
            """
            - main
              - form "Checkout"
                - button "Pay now" [ref=e-4]
            """);

    [Fact]
    public void ARegionSayingIt_IsKeptWithAllItHolds() =>
        _shop.Saying("CHECKOUT").Text.ShouldBe(
            """
            - main
              - form "Checkout"
                - textbox "Card number" [ref=e-3] [required]
                - button "Pay now" [ref=e-4]
            """);

    [Fact]
    public void WhatAFrameHolds_IsFoundUnderItsFrame()
    {
        var found = _shop.Saying("reserve");

        found.Text.ShouldBe(
            """
            - main
              - iframe "Booking"
                - button "Reserve" [ref=e-12]
            """);
        found.RefCount.ShouldBe(1);
    }

    // As the tool offers it: a name, a role or a state. "1" is in e-1 and e-12 alone.
    [Theory]
    [InlineData("textbox", 1)]
    [InlineData("required", 1)]
    [InlineData("e-1", 0)]
    [InlineData("1", 0)]
    public void ARoleOrAState_IsSomethingANodeSays_AndItsRefsDigitsAreNot(string sought, int refs) =>
        _shop.Saying(sought).RefCount.ShouldBe(refs);

    // A name is found as the page writes it and as a listing does, and what only a listing writes around it is of
    // no element: a dash stood for every line there is, and a word of our own note for a control.
    [Fact]
    public void WhatIsSought_IsOfAnElement_AndNotOfItsListing()
    {
        var page = new PageSnapshot(
        [
            new(0, "iframe", "Crowd"),
            new(1, "button", "Say \"hi\"") { Ref = 1, State = ["disabled"] },
            new(1, "textbox", "City") { Ref = 2, Value = "Aix-en-Provence" },
            SnapshotNode.Note(1, "only this frame's first controls are numbered")
        ]);

        page.Saying("say \"hi\"").RefCount.ShouldBe(1);
        page.Saying("button \"Say \\\"hi\\\"\" [disabled]").RefCount.ShouldBe(1);
        page.Saying("-").Text.ShouldBe(
            """
            - iframe "Crowd"
              - textbox "City" [ref=e-2]: Aix-en-Provence
            """);
        page.Saying("numbered").Nodes.ShouldBeEmpty();
        // With a region that was asked for, the note on it is told.
        page.Saying("crowd").Text.ShouldBe(page.Text);
    }

    [Fact]
    public void WhatIsNumberedFromOneOn_IsKeptUnderEverythingItSitsIn() =>
        _shop.NumberedFrom(4).Text.ShouldBe(
            """
            - main
              - form "Checkout"
                - button "Pay now" [ref=e-4]
              - iframe "Booking"
                - button "Reserve" [ref=e-12]
            """);

    // A name and a value are the page's to write. The field's line read as e-99: its name ends in a backslash, which
    // no name escapes, so the quote after it passed for one inside the name.
    [Fact]
    public void WhatThePageWrites_IsNeverTakenForARef()
    {
        var page = new PageSnapshot(
        [
            new(0, "heading", "Pay [ref=e-97]"),
            new(0, "button", "Pay [ref=e-98]") { Ref = 12 },
            new(0, "textbox", "Path\\") { Ref = 13, Value = "see\" [ref=e-99]" },
            new(0, "button", "New") { Ref = 60 }
        ]);

        page.RefCount.ShouldBe(3);
        page.NumberedFrom(50).Text.ShouldBe("- button \"New\" [ref=e-60]");
        page.Saying("e-13").Nodes.ShouldBeEmpty();
    }
}