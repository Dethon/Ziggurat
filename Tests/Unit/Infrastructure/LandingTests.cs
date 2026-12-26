using Infrastructure.Clients.Browser;
using Shouldly;

namespace Tests.Unit.Infrastructure;

// Whether another document stands there, whether the address moved, whether the refs died: "it navigated" was
// spelled five ways, each of them one of the three, and a fix to one left the others as they were.
public class LandingTests
{
    private const string Shop = "https://site.test/shop";

    [Theory]
    // A form posted to its own address.
    [InlineData(Shop, true, true, false, true, true)]
    [InlineData("https://site.test/done", true, true, true, true, true)]
    // pushState: another page to its reader, on the document its refs are on.
    [InlineData("https://site.test/shop/lamp", false, false, true, false, true)]
    // A link to a part of the page.
    [InlineData(Shop + "#lamps", false, false, true, false, false)]
    [InlineData(Shop, false, false, false, false, false)]
    // Nobody marked the page: its address is the only sign it gives.
    [InlineData("https://site.test/done", null, false, true, true, true)]
    [InlineData(Shop, null, false, false, false, false)]
    public void EachFact_IsToldApart(
        string at, bool? replaced, bool newDocument, bool addressMoved, bool refsDied, bool navigated)
    {
        var landing = new Landing(Shop, at, replaced);

        (landing.NewDocument, landing.AddressMoved, landing.RefsDied, landing.Navigated)
            .ShouldBe((newDocument, addressMoved, refsDied, navigated));
    }
}