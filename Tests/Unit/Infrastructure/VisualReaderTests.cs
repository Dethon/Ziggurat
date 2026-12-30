using System.Text;
using AngleSharp.Html.Parser;
using Domain.Contracts;
using Domain.Tools.FileSystem;
using Infrastructure.HtmlProcessing;
using Shouldly;

namespace Tests.Unit.Infrastructure;

// Which pages a chat can draw as a visual: the ones that lose nothing in a frame with no scripts and no
// network. Any other is a file to download, and the model is told what kept it from being drawn.
public class VisualReaderTests
{
    [Theory]
    [InlineData("""<!doctype html><html lang="es"><head><title>Week</title><style>p{color:red}</style></head><body><p>Hi</p></body></html>""")]
    [InlineData("""<svg viewBox="0 0 10 10"><defs><linearGradient id="g"/></defs><rect fill="url(#g)" width="9" height="9"/><use href="#g"/></svg>""")]
    [InlineData("""<img src="data:image/png;base64,AAAA" alt=""><style>@font-face{font-family:x;src:url("data:font/woff2;base64,AAAA")}</style>""")]
    [InlineData("""<p>See <a href="https://example.org/flat">the flat</a> or <a href="#more">more</a></p><details><summary>s</summary>x</details>""")]
    [InlineData("""<link rel="canonical" href="https://example.org/"><p>A page that names where it came from</p>""")]
    public void APageThatNeedsNothingFromOutside_IsDrawn(string html) =>
        Read(html).ShouldBeOfType<VisualReading.Drawn>();

    [Theory]
    [InlineData("<p>x</p><script>draw()</script>", "script")]
    [InlineData("<svg><script>draw()</script></svg>", "script")]
    [InlineData("""<button onclick="more()">More</button>""", "onclick")]
    [InlineData("""<img src="https://example.org/a.png">""", "https://example.org/a.png")]
    [InlineData("""<img src="chart.png">""", "chart.png")]
    [InlineData("""<img src="data:image/png;base64,AAAA" srcset="big.png 2x">""", "big.png")]
    [InlineData("""<link rel="stylesheet" href="https://cdn.example.org/a.css">""", "https://cdn.example.org/a.css")]
    [InlineData("""<svg><image href="photo.jpg"/></svg>""", "photo.jpg")]
    [InlineData("""<svg><use xlink:href="icons.svg#a"/></svg>""", "icons.svg#a")]
    [InlineData("""<style>@import "https://example.org/b.css";</style>""", "https://example.org/b.css")]
    [InlineData("""<style>@font-face{font-family:x;src:url(https://example.org/c.woff2)}</style>""", "https://example.org/c.woff2")]
    [InlineData("""<p style="background:url('d.png')">x</p>""", "d.png")]
    [InlineData("""<iframe srcdoc="<p>x</p>"></iframe>""", "iframe")]
    [InlineData("""<video src="clip.mp4"></video>""", "clip.mp4")]
    public void APageThatNeedsWhatAVisualLacks_IsAFile_AndTheReasonNamesIt(string html, string named) =>
        Read(html).ShouldBeOfType<VisualReading.AFile>().Reason.ShouldContain(named);

    [Fact]
    public void EveryReasonIsNamedAtOnce_AndALongAddressIsCut()
    {
        var reason = Read($"""<script></script><img src="{new string('a', 500)}.png">""").ShouldBeOfType<VisualReading.AFile>().Reason;

        reason.ShouldContain("script");
        reason.ShouldContain("aaaa");
        reason.Length.ShouldBeLessThan(600);
    }

    [Fact]
    public void APageOverTheCeiling_OrInAnotherEncoding_IsAFile()
    {
        new VisualReader().Read(new byte[VisualReader.MaxBytes + 1]).ShouldBeOfType<VisualReading.AFile>().Reason.ShouldContain("5 MB");
        new VisualReader().Read(Encoding.Latin1.GetBytes("<p>Cáceres</p>")).ShouldBeOfType<VisualReading.AFile>().Reason.ShouldContain("UTF-8");
    }

    // Quadratic, this list held a core of the agent for minutes, and a page that would have done it is one a model
    // may have copied.
    [Fact]
    public async Task AListOfPicturesMostlySpaces_IsReadInOneGo() =>
        (await Task.Run(() => Read($"""<img srcset="a ,{new string(' ', 400_000)}">""")).WaitAsync(TimeSpan.FromSeconds(10)))
            .ShouldBeOfType<VisualReading.AFile>();

    // The page starts from the stylesheet, so it looks the same downloaded or sent somewhere else, and its
    // own styles come after it, so they win.
    [Fact]
    public void ADrawnPage_KeepsWhatWasWritten_BehindTheStylesheet()
    {
        const string html = """<!doctype html><html lang="es"><head><title>Días</title><style>body{margin:9px}</style></head><body class="wide"><p>Cáceres</p></body></html>""";

        var page = Encoding.UTF8.GetString(Read(html).ShouldBeOfType<VisualReading.Drawn>().Page);

        page.ShouldStartWith("<!doctype html>");
        page.ShouldEndWith(html);
        using var document = new HtmlParser().ParseDocument(page);
        document.Title.ShouldBe("Días");
        document.DocumentElement.GetAttribute("lang").ShouldBe("es");
        document.Head!.QuerySelectorAll("style").Select(s => s.TextContent).ShouldBe([VisualStylesheet.Css, "body{margin:9px}"]);
        document.Body!.QuerySelector("p")!.TextContent.ShouldBe("Cáceres");
    }

    // A byte-order mark in the middle of a page is a letter, and a letter begins its body.
    [Fact]
    public void AByteOrderMark_DoesNotEndUpInsideThePage()
    {
        var page = new VisualReader().Read(Encoding.UTF8.Preamble.ToArray().Concat("<title>t</title>"u8.ToArray()).ToArray())
            .ShouldBeOfType<VisualReading.Drawn>().Page;

        Encoding.UTF8.GetString(page).ShouldNotContain("\uFEFF");
    }

    private static VisualReading Read(string html) => new VisualReader().Read(Encoding.UTF8.GetBytes(html));
}