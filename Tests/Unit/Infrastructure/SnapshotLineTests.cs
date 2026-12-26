using Infrastructure.Clients.Browser;
using Shouldly;

namespace Tests.Unit.Infrastructure;

// A name and a value are the page's to write, so what they say is never taken for the line's own ref.
public class SnapshotLineTests
{
    [Theory]
    [InlineData("""- button "Pay" [ref=e-12]""", "e-12")]
    [InlineData("""    - button [ref=e-12]""", "e-12")]
    [InlineData("""- textbox "Card" [ref=e-3]: 4242 [required] [focused]""", "e-3")]
    [InlineData("""- button "Pay [ref=e-99]" [ref=e-12]""", "e-12")]
    [InlineData("""- button "a \" [ref=e-99]" [ref=e-12]""", "e-12")]
    [InlineData("""- textbox "Note" [ref=e-12]: see "this" [ref=e-99]""", "e-12")]
    [InlineData("""- heading "Pay [ref=e-99]" """, null)]
    [InlineData("""- textbox "Note": [ref=e-99]""", null)]
    public void ALinesRef_IsTheOneItWasGiven(string line, string? expected) =>
        SnapshotLine.RefOf(line).ShouldBe(expected);

    [Fact]
    public void ALineWithoutItsRef_KeepsWhatThePageWrote() =>
        SnapshotLine.WithoutRef("""  - button "Pay [ref=e-99]" [ref=e-12] [disabled]""")
            .ShouldBe("""  - button "Pay [ref=e-99]" [disabled]""");

    [Fact]
    public void ANameSayingARef_IsNeitherNumberedNorCountedByIt()
    {
        const string page =
            """
            - main
              - button "Pay [ref=e-99]" [ref=e-12]
              - button "New" [ref=e-60]
            """;

        SnapshotFind.NumberedFrom(page, 50).ShouldBe(
            """
            - main
              - button "New" [ref=e-60]
            """);
        SnapshotFind.RefCount(page).ShouldBe(2);
    }
}