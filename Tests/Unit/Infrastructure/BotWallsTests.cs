using System.Text.Json;
using Domain.Contracts;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure;

// Whose check stands where the page should be, and what gets past it: waiting, a person, or nothing.
public class BotWallsTests
{
    private static BotWalls.Probe Page(
        string text = "", int status = 403, string[]? marks = null, string[]? shown = null, string[]? sources = null,
        bool cloudflare = false, string url = "https://shop.test/", int? length = null, BotWalls.Form[]? forms = null) =>
        new(url, text, length ?? text.Length, status, marks ?? [], shown ?? [], sources ?? [], cloudflare, forms ?? []);

    public static TheoryData<string, string, BotWallKind> Walls => new()
    {
        { "cloudflare check", "Cloudflare", BotWallKind.Clearing },
        { "cloudflare block", "Cloudflare", BotWallKind.Refused },
        { "human", "HUMAN", BotWallKind.Person },
        { "human over a page", "HUMAN", BotWallKind.Person },
        { "datadome captcha", "DataDome", BotWallKind.Person },
        { "datadome interstitial", "DataDome", BotWallKind.Clearing },
        { "datadome's script alone", "DataDome", BotWallKind.Clearing },
        { "datadome ban", "DataDome", BotWallKind.Refused },
        { "akamai check", "Akamai", BotWallKind.Clearing },
        { "akamai block", "Akamai", BotWallKind.Refused },
        { "imperva", "Imperva", BotWallKind.Person },
        { "aws check", "AWS WAF", BotWallKind.Clearing },
        { "aws captcha", "AWS WAF", BotWallKind.Person },
        { "google", "Google", BotWallKind.Person },
        { "a captcha on a refusal", "a captcha", BotWallKind.Person },
        { "amazon's button", "Amazon", BotWallKind.Button },
        { "a storefront's lone button", "Amazon", BotWallKind.Button },
        { "amazon's captcha", "Amazon", BotWallKind.Person }
    };

    private const string DataDomeScript = "https://ct.captcha-delivery.com/c.js";
    private const string Continue = "Click the button below to continue shopping";
    private const string Storefront = "https://www.amazon.es/dp/X";

    private static BotWalls.Probe Standing(string wall) => wall switch
    {
        "cloudflare check" => Page("Un momento…", cloudflare: true),
        "cloudflare block" => Page("Sorry, you have been blocked\nCloudflare Ray ID: 1", marks: ["#cf-error-details"]),
        "human" => Page("Press & Hold", marks: ["#px-captcha"], shown: ["#px-captcha"]),
        "human over a page" => Page("A shop", 200, ["#px-captcha"], ["#px-captcha"], length: 9000),
        "datadome captcha" => Page(sources: [DataDomeScript, "https://geo.captcha-delivery.com/captcha/?cid=1&t=fe"]),
        "datadome interstitial" => Page(sources: ["https://geo.captcha-delivery.com/interstitial/?cid=1"]),
        "datadome's script alone" => Page(sources: [DataDomeScript]),
        "datadome ban" => Page(sources: [DataDomeScript, "https://geo.captcha-delivery.com/captcha/?cid=1&t=bv"]),
        "akamai check" => Page(status: 200, marks: ["#sec-if-cpt-container"]),
        "akamai block" => Page("Access Denied\nYou don't have permission\nReference #18.1"),
        "imperva" => Page("Request unsuccessful. Incapsula incident ID: 1-2"),
        "aws check" => Page(status: 202, marks: ["#challenge-container"], sources: ["https://x.token.awswaf.com/challenge.js"]),
        "aws captcha" => Page(status: 405, marks: ["#captcha-container"], sources: ["https://x.captcha.awswaf.com/captcha.js"]),
        "google" => Page("Our systems have detected unusual traffic", 429, url: "https://www.google.com/sorry/index?continue=x"),
        "a captcha on a refusal" => Page("Are you human?", marks: [".h-captcha"]),
        "amazon's button" => Page(Continue, 200, forms: [new("/errors/validateCaptcha", OnlyAButton: true)]),
        "a storefront's lone button" => Page(Continue, 200, url: Storefront, forms: [new("../errors/continue", OnlyAButton: true)]),
        "amazon's captcha" => Page("Type the characters", 200, forms: [new("/errors/validateCaptcha", OnlyAButton: false)]),
        _ => throw new ArgumentOutOfRangeException(nameof(wall))
    };

    [Theory]
    [MemberData(nameof(Walls))]
    public void AWall_IsToldByItsVendorsMarks_AndByWhatGetsPastIt(string wall, string vendor, BotWallKind kind) =>
        BotWalls.Classify(Standing(wall)).ShouldNotBeNull().Told.ShouldBe(new BotWall(vendor, kind));

    // A page about walls, one that carries their scripts, and a form with a captcha of its own are pages.
    [Fact]
    public void APage_IsNoWall()
    {
        BotWalls.Classify(Page("How Cloudflare says you have been blocked", 200, length: 6000)).ShouldBeNull();
        BotWalls.Classify(Page("Contact us", 200, [".g-recaptcha"], [".g-recaptcha"])).ShouldBeNull();
        BotWalls.Classify(Page("A shop", 200, sources: ["https://js.datadome.co/tags.js"])).ShouldBeNull();
        BotWalls.Classify(Page("Access denied. Ask the owner for access.")).ShouldBeNull();
        BotWalls.Classify(Page("A shop", 200, marks: ["#px-captcha"])).ShouldBeNull();
        BotWalls.Classify(Page("Not found", 404, sources: ["https://js.datadome.co/tags.js", "https://shop.test/dd.js"])).ShouldBeNull();
    }

    // A button nobody asked to press can be an order's or a subscription's: only the gate's own form is the gate
    // anywhere, and a storefront's lone button only on a page with nothing else to say.
    [Fact]
    public void ALoneButton_IsNoGate()
    {
        BotWalls.Form alone = new("/subscribe", OnlyAButton: true);

        BotWalls.Classify(Page(Continue, 200, forms: [alone])).ShouldBeNull();
        // The gate only asks; a step that confirms something posts it.
        BotWalls.Classify(Page("Confirm", 200, url: Storefront, forms: [alone with { Posts = true }])).ShouldBeNull();
        BotWalls.Classify(Page("Your order: a lamp", 200, url: Storefront, forms: [alone], length: 900)).ShouldBeNull();
        BotWalls.Classify(Page(Continue, 200, url: Storefront, forms: [alone, new("/s", OnlyAButton: false)])).ShouldBeNull();
        BotWalls.Classify(Page(Continue, 200, url: "https://amazon.shop.test/", forms: [alone])).ShouldBeNull();
    }

    // What a browse goes past a wall with: the address its captcha is answered at, and the button.
    [Fact]
    public void WhatGetsPastAWall_IsToldWithIt()
    {
        BotWalls.Classify(Standing("datadome captcha"))!.CaptchaUrl.ShouldBe("https://geo.captcha-delivery.com/captcha/?cid=1&t=fe");
        BotWalls.Classify(Standing("datadome ban"))!.CaptchaUrl.ShouldBeNull();
        BotWalls.Classify(Standing("amazon's button"))!.Button.ShouldBe("form[action*='/errors/validateCaptcha']");
        BotWalls.Classify(Standing("a storefront's lone button"))!.Button.ShouldBe("form");
        BotWalls.Classify(Standing("amazon's captcha"))!.Button.ShouldBeNull();
    }

    private static BoundedPage Showing(params BotWalls.Probe[] pages)
    {
        var page = new Mock<IPage>();
        var next = 0;
        page.Setup(p => p.MainFrame.EvaluateAsync<JsonElement>(It.IsAny<string>(), It.IsAny<object?>()))
            .ReturnsAsync(() => JsonSerializer.SerializeToElement(
                pages[Math.Min(next++, pages.Length - 1)], JsonSerializerOptions.Web));
        return new BoundedPage(page.Object, TimeProvider.System);
    }

    [Fact]
    public async Task ACheckThatNeverClears_WantsAPerson()
    {
        var (wall, cleared) = await BotWalls.SettleAsync(
            Showing(Page(cloudflare: true)), TimeSpan.Zero, CancellationToken.None);

        wall.ShouldNotBeNull().Told.ShouldBe(new BotWall("Cloudflare", BotWallKind.Person));
        cleared.ShouldBeFalse();
    }

    [Fact]
    public async Task ACheckThatClears_IsWaitedOut_AndAnOrdinaryPageIsNot()
    {
        (await BotWalls.SettleAsync(
                Showing(Page(cloudflare: true), Page("A shop", 200)), BotWalls.Patience, default))
            .ShouldBe((null, true));
        (await BotWalls.SettleAsync(Showing(Page("A shop", 200)), BotWalls.Patience, default))
            .ShouldBe((null, false));
    }
}