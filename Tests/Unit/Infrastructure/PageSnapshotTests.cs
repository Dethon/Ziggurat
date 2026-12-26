using Infrastructure.Clients.Browser;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public class PageSnapshotTests
{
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
}