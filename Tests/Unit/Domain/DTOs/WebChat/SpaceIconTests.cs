using System.Xml.Linq;
using Domain.DTOs.WebChat;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.Unit.Domain.DTOs.WebChat;

// A space's home screen icon and a built app's are one drawing, filled with the colour each was
// given: the chat client's host and the apps server both serve it.
public class SpaceIconTests
{
    [Fact]
    public void TheIcon_IsFilledWithTheColourGiven()
    {
        var svg = XDocument.Parse(SpaceIcon.Svg("#e9601f"));

        svg.Root!.Name.LocalName.ShouldBe("svg");
        svg.Descendants().ShouldContain(e => (string?)e.Attribute("fill") == "#e9601f");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("red")]
    [InlineData("#e9601f\" onload=\"alert(1)")]
    public void AnythingButAHexColour_DrawsTheDefaultAccent(string? color)
    {
        var svg = XDocument.Parse(SpaceIcon.Svg(color));

        svg.Descendants().ShouldContain(e => (string?)e.Attribute("fill") == SpaceConfig.DefaultAccentColor);
        svg.Descendants().ShouldNotContain(e => e.Attribute("onload") != null);
    }

    // An app's own drawing carries the same corner badge every app's icon does. It goes in as a picture,
    // never as markup: an image runs no script and loads nothing, and its ids cannot collide with the
    // badge's.
    [Fact]
    public void AnAppsOwnDrawing_IsShownWithTheBadge_AsAPictureNeverAsMarkup()
    {
        var own = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 10 10\" onload=\"alert(1)\"><rect id=\"cut\" width=\"10\" height=\"10\" fill=\"#123456\"/></svg>"u8.ToArray();

        var svg = XDocument.Parse(SpaceIcon.Badged(own));

        svg.Root!.Name.LocalName.ShouldBe("svg");
        var picture = svg.Descendants().Where(e => e.Name.LocalName == "image").ShouldHaveSingleItem();
        ((string?)picture.Attribute("href")).ShouldBe($"data:image/svg+xml;base64,{Convert.ToBase64String(own)}");
        svg.Descendants().ShouldContain(e => (string?)e.Attribute("fill") == "#16192a");
        svg.Descendants().ShouldNotContain(e => (string?)e.Attribute("fill") == "#123456");
        svg.Descendants().ShouldNotContain(e => e.Attribute("onload") != null);
    }

    // The mark every space and built app shares is drawn from shapes: typed, it was whatever the device's
    // font had for the characters.
    [Fact]
    public void TheMark_IsDrawn_NeverTyped()
    {
        new[] { SpaceIcon.Svg("#e9601f"), SpaceIcon.Tab("#e9601f"), SpaceIcon.Svg("#e9601f", SpaceMark.Cat) }
            .SelectMany(svg => XDocument.Parse(svg).Descendants())
            .ShouldNotContain(e => e.Name.LocalName == "text");
    }

    // The cat is a white cat whatever the space: its colour is carried by the badge's disc, so a person
    // who picked her still sees which space an icon opens.
    [Fact]
    public void TheCat_KeepsHerOwnColours_AndTheBadgeCarriesTheSpaces()
    {
        var svg = XDocument.Parse(SpaceIcon.Svg("#3b82f6", SpaceMark.Cat));

        var fills = svg.Descendants().Select(e => (string?)e.Attribute("fill")).ToList();
        fills.ShouldContain("#ffffff");
        fills.ShouldContain("#f9a8c4");
        fills.ShouldContain("#fbbf24");
        var disc = svg.Descendants().Where(e => e.Name.LocalName == "circle").ShouldHaveSingleItem();
        ((string?)disc.Attribute("fill")).ShouldBe("#3b82f6");
    }

    [Theory]
    [InlineData("cat", SpaceMark.Cat)]
    [InlineData(null, SpaceMark.Orbit)]
    [InlineData("", SpaceMark.Orbit)]
    [InlineData("orbit", SpaceMark.Orbit)]
    [InlineData("CAT", SpaceMark.Orbit)]
    [InlineData("cat\" onload=\"alert(1)", SpaceMark.Orbit)]
    public void AMarkIsNamedExactly_AndAnythingElseIsTheOrbit(string? name, SpaceMark mark)
    {
        SpaceIcon.MarkOf(name).ShouldBe(mark);
    }

    // The orbit's address names no mark, so what an installed app's manifest already links stays the
    // same address; only the device that picked the cat asks for her.
    [Fact]
    public void TheIconsAddress_NamesTheColour_AndTheMarkOnlyWhenItIsTheCat()
    {
        SpaceIcon.Url("#e9601f").ShouldBe("/icon.svg?color=%23e9601f");
        SpaceIcon.Url("#e9601f", SpaceMark.Cat).ShouldBe("/icon.svg?color=%23e9601f&mark=cat");
        SpaceIcon.TabUrl("#e9601f").ShouldBe("/tab-icon.svg?color=%23e9601f");
        SpaceIcon.TabUrl("#e9601f", SpaceMark.Cat).ShouldBe("/tab-icon.svg?color=%23e9601f&mark=cat");
    }

    // A tab is sixteen pixels: the orbit fills it alone, without the badge. The cat keeps hers, since
    // the badge is where she says which space this is.
    [Fact]
    public void ATabsIcon_IsTheOrbitAlone_AndTheCatWithHerBadge()
    {
        var orbit = XDocument.Parse(SpaceIcon.Tab("#3b82f6"));

        orbit.Descendants().ShouldNotContain(e => e.Name.LocalName == "clipPath");
        orbit.Descendants().Where(e => e.Name.LocalName == "circle")
            .ShouldAllBe(e => (string?)e.Attribute("fill") == "#3b82f6" || (string?)e.Attribute("stroke") == "#3b82f6");
        SpaceIcon.Tab("#3b82f6", SpaceMark.Cat).ShouldBe(SpaceIcon.Svg("#3b82f6", SpaceMark.Cat));
    }

    // The page's first tab icon is a file, shown before any script has run: it is the default space's.
    [Fact]
    public void ThePagesFirstTabIcon_IsTheDefaultSpacesOrbit()
    {
        var file = Path.Combine(TestHelpers.FindSolutionRoot(), "WebChat.Client", "wwwroot", "favicon.svg");

        File.ReadAllText(file).Trim().ShouldBe(SpaceIcon.Tab(null).Trim());
    }

    // An installed app's title bar is painted in the manifest's theme colour, with the icon on it: in
    // the space's own colour the orbit, drawn in that colour, was invisible there. The bar is a shade
    // of the space's colour the mark stands out from: darker, or lighter where the colour is already
    // too dark to darken away from.
    [Theory]
    [InlineData("#e9601f", "#692b0e")]
    [InlineData("#e3c727", "#7d6d15")]
    [InlineData("#2a9d8f", "#134740")]
    [InlineData("#1e3a5f", "#78899f")]
    [InlineData("#f80", "#804400")]
    [InlineData("#e9601fff", "#692b0e")]
    [InlineData("red", "#692b0e")]
    [InlineData(null, "#692b0e")]
    public void TheBarAnIconSitsOn_IsAShadeOfTheSpacesColour_TheMarkStandsOutFrom(string? color, string bar)
    {
        var shade = SpaceIcon.BarColor(color);

        shade.ShouldBe(bar);
        var accent = SpaceConfig.IsValidHexColor(color) ? color! : SpaceConfig.DefaultAccentColor;
        Contrast(Luminance(accent), Luminance(shade)).ShouldBeGreaterThanOrEqualTo(3);
    }

    private static double Contrast(double one, double other) =>
        (Math.Max(one, other) + 0.05) / (Math.Min(one, other) + 0.05);

    private static double Luminance(string hex)
    {
        var digits = hex.Length == 4 ? string.Concat(hex[1..].Select(c => $"{c}{c}")) : hex[1..7];
        var channels = Enumerable.Range(0, 3)
            .Select(i => Convert.ToInt32(digits.Substring(i * 2, 2), 16) / 255.0)
            .Select(v => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4))
            .ToArray();
        return 0.2126 * channels[0] + 0.7152 * channels[1] + 0.0722 * channels[2];
    }
}