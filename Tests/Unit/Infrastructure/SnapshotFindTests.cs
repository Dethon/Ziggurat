using Infrastructure.Clients.Browser;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public class SnapshotFindTests
{
    private const string Page =
        """
        - navigation "Site"
          - link "Home" [ref=e-1]
          - link "Payments" [ref=e-2]
        - main
          - form "Checkout"
            - textbox "Card number" [ref=e-3] [required]
            - button "Pay now" [ref=e-4]
          - iframe "Booking"
            - button "Reserve" [ref=e-12]
        """;

    [Fact]
    public void ALineSayingIt_IsKeptUnderEverythingItSitsIn()
    {
        SnapshotFind.Lines(Page, "pay now").ShouldBe(
            """
            - main
              - form "Checkout"
                - button "Pay now" [ref=e-4]
            """);
    }

    [Fact]
    public void ARegionSayingIt_IsKeptWithAllItHolds()
    {
        SnapshotFind.Lines(Page, "CHECKOUT").ShouldBe(
            """
            - main
              - form "Checkout"
                - textbox "Card number" [ref=e-3] [required]
                - button "Pay now" [ref=e-4]
            """);
    }

    [Fact]
    public void ARoleOrAState_IsSomethingALineSays_AndARefsDigitsAreNot()
    {
        SnapshotFind.Lines(Page, "required").ShouldContain("Card number");
        SnapshotFind.Lines(Page, "e-1").ShouldBeEmpty();
        // "1" is in e-1 and e-12 alone.
        SnapshotFind.Lines(Page, "1").ShouldBeEmpty();
    }

    [Fact]
    public void WhatAFrameHolds_IsFoundUnderItsFrame()
    {
        var found = SnapshotFind.Lines(Page, "reserve");

        found.ShouldBe(
            """
            - main
              - iframe "Booking"
                - button "Reserve" [ref=e-12]
            """);
        SnapshotFind.RefCount(found).ShouldBe(1);
    }
}