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