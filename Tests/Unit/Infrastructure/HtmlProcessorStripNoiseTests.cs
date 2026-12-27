using AngleSharp.Html.Parser;
using Domain.Contracts;
using Domain.Judgments;
using Infrastructure.HtmlProcessing;
using Shouldly;

namespace Tests.Unit.Infrastructure;

// The page's serialisation arrives as the browser holds it, styles and scripts and all: what is not
// text comes out of the copy being read, since it no longer comes out of the page itself.
public class HtmlProcessorStripNoiseTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatIsNotText_IsNotRead(bool readability)
    {
        var html = $$"""
                   <!DOCTYPE html><html><head><title>Shop</title><style>.menu { display: none }</style></head>
                   <body><article>
                   <h1>Winter coats</h1>
                   <script>window.tracker = 'beacon-code';</script>
                   <noscript>Turn scripts on</noscript>
                   <svg><text>drawn-label</text></svg>
                   <iframe srcdoc="framed-markup"></iframe>
                   <p>{{string.Join(" ", Enumerable.Repeat("A warm coat for a cold month.", 40))}}</p>
                   </article></body></html>
                   """;
        var request = new BrowseRequest("s", "https://shop.test/", UseReadability: readability)
        {
            Caller = JudgmentCaller.None
        };

        var content = (await HtmlProcessor.ProcessAsync(request, html, CancellationToken.None)).Content.ShouldNotBeNull();

        content.ShouldContain("A warm coat");
        new[] { "display: none", "beacon-code", "Turn scripts on", "drawn-label", "framed-markup" }
            .Where(content.Contains).ShouldBeEmpty();
    }

    // Read short and without their tracking, in the copy: on the page itself they stay as the site wrote them.
    [Theory]
    [InlineData("https://shop.test/p?utm_source=x&id=2&ref=abc#top", "/p?id=2#top")]
    [InlineData("https://www.shop.test/p?cid=9", "/p")]
    [InlineData("item?ref=abc&id=2", "/coats/item?id=2")]
    [InlineData("https://other.test/a?utm_campaign=x&q=coats", "https://other.test/a?q=coats")]
    [InlineData("mailto:someone@shop.test?ref=abc", "mailto:someone@shop.test?ref=abc")]
    [InlineData("#sizes", "/coats/winter#sizes")]
    public void ALink_IsReadWithoutItsTracking_AndShortWhereItIsTheSitesOwn(string written, string read)
    {
        var document = new HtmlParser().ParseDocument($"""<a id="link" href="{written.Replace("&", "&amp;")}">Go</a>""");

        HtmlProcessor.StripNoise(document, new Uri("https://shop.test/coats/winter"));

        document.GetElementById("link")!.GetAttribute("href").ShouldBe(read);
    }

    // Another port is another server, whatever it is called, and the scheme's own port is the site's.
    [Theory]
    [InlineData("https://shop.test:8443/admin", "https://shop.test:8443/admin")]
    [InlineData("https://shop.test:8443/admin?utm_source=x", "https://shop.test:8443/admin")]
    [InlineData("http://shop.test/p", "/p")]
    [InlineData("//cdn.test/a", "https://cdn.test/a")]
    public void ALinkToAnotherServer_KeepsWhereItLeads(string written, string read) =>
        ReadLink($"""<a id="link" href="{written}">Go</a>""").ShouldBe(read);

    // A page may say what its links are relative to, and a person's click follows that.
    [Theory]
    [InlineData("/catalogue/", "item", "/catalogue/item")]
    [InlineData("https://other.test/docs/", "item", "https://other.test/docs/item")]
    [InlineData("https://other.test/docs/", "/item", "https://other.test/item")]
    [InlineData("https://other.test/docs/", "https://shop.test/p", "/p")]
    [InlineData("not a web address:", "item", "/coats/item")]
    public void ALink_LeadsWhereThePagesBaseSays(string pageBase, string written, string read) =>
        ReadLink($"""<base href="{pageBase}"><a id="link" href="{written}">Go</a>""").ShouldBe(read);

    private static string? ReadLink(string markup)
    {
        var document = new HtmlParser().ParseDocument(markup);
        HtmlProcessor.StripNoise(document, new Uri("https://shop.test/coats/winter"));
        return document.GetElementById("link")!.GetAttribute("href");
    }

    [Fact]
    public void APictureTooSmallToList_LosesItsAddress_AndAListedOneKeepsIt()
    {
        var document = new HtmlParser().ParseDocument(
            $"""
             <img id="listed" {PageImageEntry.RefAttribute}="i-1" src="/big.png" srcset="/big-2x.png 2x" data-src="/lazy.png">
             <img id="small" src="/pixel.png">
             """);

        HtmlProcessor.StripNoise(document);

        var listed = document.GetElementById("listed")!;
        listed.GetAttribute("src").ShouldBe("/big.png");
        listed.HasAttribute("srcset").ShouldBeFalse();
        listed.HasAttribute("data-src").ShouldBeFalse();
        document.GetElementById("small")!.HasAttribute("src").ShouldBeFalse();
    }
}