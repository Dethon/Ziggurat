using System.Text.RegularExpressions;
using Domain.Contracts;
using Domain.Judgments;
using Infrastructure.HtmlProcessing;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public class HtmlProcessorTests
{
    [Fact]
    public async Task ProcessAsync_HtmlDeclaresLegacyCharset_PreservesUnicodeAccents()
    {
        // Playwright's page.ContentAsync() returns a correctly-decoded Unicode string even when the
        // site declares and serves a legacy charset (aemet.es serves ISO-8859-15). The serialized
        // HTML still carries the <meta charset> tag. If the markdown extractor re-decodes that
        // already-decoded string through the meta charset, every accented char double-encodes
        // (é -> Ã©, ° -> Â°). The accents must survive verbatim.
        var html = """
                   <!DOCTYPE html>
                   <html>
                   <head>
                       <meta http-equiv="Content-Type" content="text/html; charset=ISO-8859-15" />
                       <title>Predicción 7 días</title>
                   </head>
                   <body>
                       <p>El miércoles habrá lluvia en Cáceres. Temperatura máxima 30°C.</p>
                   </body>
                   </html>
                   """;
        var request = new BrowseRequest(SessionId: "test", Url: "https://www.aemet.es/") { Caller = JudgmentCaller.None };

        var result = await HtmlProcessor.ProcessAsync(request, html, CancellationToken.None);

        result.Content.ShouldNotBeNull();
        result.Content.ShouldNotContain("Ã");
        result.Content.ShouldNotContain("Â");
        result.Content.ShouldContain("miércoles");
        result.Content.ShouldContain("Cáceres");
        result.Content.ShouldContain("30°C");
        result.Title.ShouldBe("Predicción 7 días");
    }

    [Fact]
    public async Task ProcessAsync_WithNonMatchingSelector_ReturnsPartialStatus()
    {
        // Arrange
        var html = """
                   <!DOCTYPE html>
                   <html>
                   <head><title>Test Page</title></head>
                   <body><p>Content</p></body>
                   </html>
                   """;
        var request = new BrowseRequest(SessionId: "test", Url: "http://example.com/test", Selector: ".nonexistent") { Caller = JudgmentCaller.None };

        // Act
        var result = await HtmlProcessor.ProcessAsync(request, html, CancellationToken.None);

        // Assert
        result.IsPartial.ShouldBeTrue();
        result.ErrorMessage!.ShouldContain("nonexistent");
    }

    [Fact]
    public async Task ProcessAsync_ExtractsMetadata()
    {
        // Arrange
        var html = """
                   <!DOCTYPE html>
                   <html>
                   <head>
                       <title>Test Page</title>
                       <meta name="description" content="Page description">
                       <meta name="author" content="John Doe">
                       <meta property="og:site_name" content="Example Site">
                       <meta property="article:published_time" content="2024-01-15T10:00:00Z">
                   </head>
                   <body><p>Content</p></body>
                   </html>
                   """;
        var request = new BrowseRequest(SessionId: "test", Url: "http://example.com/test") { Caller = JudgmentCaller.None };

        // Act
        var result = await HtmlProcessor.ProcessAsync(request, html, CancellationToken.None);

        // Assert
        result.Metadata.ShouldNotBeNull();
        result.Metadata.Description.ShouldBe("Page description");
        result.Metadata.Author.ShouldBe("John Doe");
        result.Metadata.SiteName.ShouldBe("Example Site");
        result.Metadata.DatePublished.ShouldBe(new DateOnly(2024, 1, 15));
    }

    [Fact]
    public async Task ProcessAsync_WithMarkdownFormat_ConvertsToMarkdown()
    {
        // Arrange
        var html = """
                   <!DOCTYPE html>
                   <html>
                   <head><title>Test</title></head>
                   <body>
                       <h1>Title</h1>
                       <p>Text with <strong>bold</strong> and <em>italic</em>.</p>
                       <a href="https://example.com">Link</a>
                   </body>
                   </html>
                   """;
        var request = new BrowseRequest(SessionId: "test", Url: "http://example.com/test") { Caller = JudgmentCaller.None };

        // Act
        var result = await HtmlProcessor.ProcessAsync(request, html, CancellationToken.None);

        // Assert
        result.Content!.ShouldContain("# Title");
        result.Content!.ShouldContain("**bold**");
        result.Content!.ShouldContain("*italic*");
        result.Content!.ShouldContain("[Link](https://example.com)");
    }

    [Fact]
    public async Task ProcessAsync_TruncatesLongContent()
    {
        // Arrange
        var longContent = string.Join("\n",
            Enumerable.Range(1, 1000).Select(i => $"<p>Paragraph {i} with some content.</p>"));
        var html = $"""
                    <!DOCTYPE html>
                    <html>
                    <head><title>Test</title></head>
                    <body>{longContent}</body>
                    </html>
                    """;
        var request = new BrowseRequest(SessionId: "test", Url: "http://example.com/test", MaxLength: 500) { Caller = JudgmentCaller.None };

        // Act
        var result = await HtmlProcessor.ProcessAsync(request, html, CancellationToken.None);

        // Assert
        result.Truncated.ShouldBeTrue();
        result.Content!.Length.ShouldBeLessThanOrEqualTo(520);
        result.ContentLength.ShouldBeGreaterThan(500); // ContentLength is total length (for pagination)
        result.Content!.ShouldContain("[Content truncated...]");
    }

    [Fact]
    public async Task ProcessAsync_WithClassSelector_ReturnsAllMatches()
    {
        // Arrange
        var html = """
                   <!DOCTYPE html>
                   <html>
                   <head><title>Test</title></head>
                   <body>
                       <div class="product">
                           <p>Product 1</p>
                       </div>
                       <div class="product">
                           <p>Product 2</p>
                       </div>
                       <div class="product">
                           <p>Product 3</p>
                       </div>
                   </body>
                   </html>
                   """;
        var request = new BrowseRequest(SessionId: "test", Url: "http://example.com/test", Selector: ".product") { Caller = JudgmentCaller.None };

        // Act
        var result = await HtmlProcessor.ProcessAsync(request, html, CancellationToken.None);

        // Assert
        result.IsPartial.ShouldBeFalse();
        result.Content.ShouldNotBeNull();
        result.Content.ShouldContain("Product 1");
        result.Content.ShouldContain("Product 2");
        result.Content.ShouldContain("Product 3");
        result.Content.ShouldContain("---"); // Separator between matches
    }

    [Fact]
    public async Task ProcessAsync_WithAnImageSelector_ListsTheEntriesInsteadOfNothing()
    {
        // A live test scoped a browse to "img" hoping for the page's image catalogue and got
        // an empty body: the converter renders an image where it meets one as a child, but a
        // selector hands it the <img> itself as the root, and a root with no children wrote
        // nothing at all.
        var html = """
                   <!DOCTYPE html>
                   <html>
                   <head><title>Test</title></head>
                   <body>
                       <img src="a.jpg" alt="A tall ship at anchor"
                            data-img-w="300" data-img-h="200" data-img-ref="i-7">
                       <img src="b.jpg" alt="The same ship under sail"
                            data-img-w="300" data-img-h="200" data-img-ref="i-8">
                   </body>
                   </html>
                   """;
        var request = new BrowseRequest(SessionId: "test", Url: "http://example.com/test", Selector: "img") { Caller = JudgmentCaller.None };

        var result = await HtmlProcessor.ProcessAsync(request, html, CancellationToken.None);

        result.IsPartial.ShouldBeFalse();
        result.Content.ShouldNotBeNull();
        result.Content.ShouldContain("[image i-7: A tall ship at anchor]");
        result.Content.ShouldContain("[image i-8: The same ship under sail]");
        result.ImageCount.ShouldBe(2);
    }

    [Fact]
    public async Task ProcessAsync_WithImagesInsideATable_ListsTheirEntries()
    {
        // A live browse of commons.wikimedia.org's featured pictures answered that the page shows
        // no images at all. Every one of its 49 content pictures sits in a gallery laid out inside
        // a <table>, and the table renderer wrote each cell as flat TextContent -- which an <img>
        // contributes nothing to. The pictures were measured, stamped and kept their src, and then
        // the one renderer that never recursed dropped every entry on the floor.
        var html = """
                   <!DOCTYPE html>
                   <html>
                   <head><title>Gallery</title></head>
                   <body>
                       <table>
                           <tr><th>Recent</th></tr>
                           <tr>
                               <td>
                                   <a href="/wiki/File:Gull.jpg">
                                       <img src="gull.jpg" alt="Black-headed gull"
                                            data-img-w="160" data-img-h="120" data-img-ref="i-2">
                                   </a>
                                   Caption text
                               </td>
                           </tr>
                       </table>
                   </body>
                   </html>
                   """;
        var request = new BrowseRequest(SessionId: "test", Url: "http://example.com/test") { Caller = JudgmentCaller.None };

        var result = await HtmlProcessor.ProcessAsync(request, html, CancellationToken.None);

        result.Content.ShouldNotBeNull();
        result.Content.ShouldContain("[image i-2: Black-headed gull]");
        result.Content.ShouldContain("Caption text");
        result.ImageCount.ShouldBe(1);
    }

    [Fact]
    public async Task ProcessAsync_WithImagesInNestedTables_ListsEachEntryOnce()
    {
        // commons.wikimedia.org lays its featured picture out in a table inside a table, and
        // QuerySelectorAll("tr") is descendant-wide: the outer table re-rendered the inner
        // table's rows, so the picture's entry was written three times. A ref names one picture,
        // so a body offering the same ref three times is a body the model cannot count from.
        var html = """
                   <!DOCTYPE html>
                   <html>
                   <head><title>Nested</title></head>
                   <body>
                       <table>
                           <tr><td>
                               <table>
                                   <tr><td>
                                       <img src="p.jpg" alt="Picture of the day"
                                            data-img-w="300" data-img-h="353" data-img-ref="i-1">
                                   </td></tr>
                               </table>
                           </td></tr>
                       </table>
                   </body>
                   </html>
                   """;
        var request = new BrowseRequest(SessionId: "test", Url: "http://example.com/test") { Caller = JudgmentCaller.None };

        var result = await HtmlProcessor.ProcessAsync(request, html, CancellationToken.None);

        result.Content.ShouldNotBeNull();
        Regex.Matches(result.Content, @"\[image i-1: Picture of the day\]").Count.ShouldBe(1);
        result.ImageCount.ShouldBe(1);
    }

    [Fact]
    public async Task ProcessAsync_NextOffset_ContinuesExactlyWhereTheCutLanded()
    {
        // The truncated body carries a "[Content truncated...]" suffix and the cut backs up to a
        // newline or past a partial image entry, so the body's length is not the consumed length.
        // NextOffset must name the source position the cut actually landed on: paging with it
        // reassembles the page with nothing skipped and nothing beyond whitespace repeated.
        var longContent = string.Join("\n",
            Enumerable.Range(1, 200).Select(i => $"<p>Paragraph {i} with some content.</p>"));
        var html = $"<html><body>{longContent}</body></html>";
        var request = new BrowseRequest(SessionId: "t", Url: "http://example.com/", MaxLength: 500) { Caller = JudgmentCaller.None };

        var whole = await HtmlProcessor.ProcessAsync(
            request with { MaxLength = 100000 }, html, CancellationToken.None);
        var window1 = await HtmlProcessor.ProcessAsync(request, html, CancellationToken.None);
        var window2 = await HtmlProcessor.ProcessAsync(
            request with { Offset = window1.NextOffset!.Value, MaxLength = 100000 },
            html, CancellationToken.None);

        window1.Truncated.ShouldBeTrue();
        var body1 = window1.Content!.Replace("\n\n[Content truncated...]", "");
        (body1 + window2.Content).ShouldBe(whole.Content);
    }

    [Fact]
    public async Task ProcessAsync_AnEntryLongerThanTheWindow_GoesOutWholeAndPagingAdvances()
    {
        // The cut backs up past a partial entry; when the window starts exactly at an entry whose
        // text exceeds the window, backing up consumes nothing and nextOffset stood still — the
        // model paged offset 20 → 20 → 20 forever while imagesBeyondWindow kept promising the
        // entry ahead. The cap is a safeguard, not an editor: the entry goes out whole instead.
        var longAlt = string.Join(" ", Enumerable.Repeat("word", 90));
        var html = $"""
            <html><body>
            <p>Some opening text.</p>
            <img src="/a.jpg" alt="{longAlt}" data-img-w="300" data-img-h="300" data-img-ref="i-1">
            <p>Text after the picture.</p>
            </body></html>
            """;
        var request = new BrowseRequest(SessionId: "t", Url: "http://example.com/", MaxLength: 300) { Caller = JudgmentCaller.None };

        var offset = 0;
        var listed = 0;
        for (var hop = 0; hop < 20; hop++)
        {
            var window = await HtmlProcessor.ProcessAsync(
                request with { Offset = offset }, html, CancellationToken.None);
            listed += window.ImageCount;
            if (window.NextOffset is not { } next)
            {
                break;
            }

            next.ShouldBeGreaterThan(offset);
            offset = next;
        }

        // Paging reached the entry: it was listed in exactly one window, whole.
        listed.ShouldBe(1);
    }

    // A window is read without the one before it: words of a hidden part read as shown wherever the part's mark was
    // in another window, and a cut within the mark left half of one.
    [Fact]
    public async Task ProcessAsync_AHiddenPartCutByAWindow_IsMarkedInEachWindow_AndNothingIsSkippedOrRepeated()
    {
        var html = "<html><body>" + string.Concat(Enumerable.Range(1, 12).Select(i =>
            $"<p>shown{i} word word word</p><div {PageMarks.Hidden}>hidden{i} {string.Join(" ", Enumerable.Repeat("lorem", i * 5))}</div>"))
            + "</body></html>";
        var whole = await readAsync(0, 100_000);

        foreach (var maxLength in Enumerable.Range(100, 60))
        {
            var windows = new List<string>();
            for (int? offset = 0; offset is { } from;)
            {
                var window = await readAsync(from, maxLength);
                windows.Add(window.Content!.Replace("\n\n[Content truncated...]", ""));
                (window.NextOffset ?? int.MaxValue).ShouldBeGreaterThan(from);
                offset = window.NextOffset;
            }

            wordsOf(string.Concat(windows)).ShouldBe(wordsOf(whole.Content!), $"maxLength {maxLength}");
            foreach (var window in windows)
            {
                var hidden = Regex.Matches(window, @"\[hidden: ([^\[\]]*)\]").Select(part => part.Groups[1].Value).ToList();
                hidden.ShouldNotContain(part => part.Contains("shown"), window);
                Regex.Replace(window, @"\[hidden: [^\[\]]*\]", "").ShouldNotMatch(@"lorem|hidden|[\[\]]", window);
            }
        }

        Task<HtmlProcessingResult> readAsync(int offset, int maxLength) => HtmlProcessor.ProcessAsync(
            new BrowseRequest("t", "http://example.com/", MaxLength: maxLength, Offset: offset) { Caller = JudgmentCaller.None },
            html, CancellationToken.None);

        static string wordsOf(string text) => Regex.Replace(text.Replace("[hidden: ", "").Replace("]", ""), @"\s", "");
    }

    // Each window reads the page again, and a carousel turns between two of them: what one hid the next shows.
    [Theory]
    [InlineData("<p>shown <span{0}>slide{1} lorem ipsum</span></p>")]
    [InlineData("<ul><li{0}>slide{1} lorem</li></ul>")]
    [InlineData("<b><li{0}>slide{1} lorem</li></b>")]
    [InlineData("<p><i><b{0}>slide{1}</b> lorem</i></p>")]
    [InlineData("<blockquote{0}><p{0}>slide{1}</p><p{0}>lorem</p></blockquote>")]
    [InlineData("<table><tr{0}><td{0}>slide{1}</td><td{0}>lorem</td></tr></table>")]
    [InlineData("<table><tr><td{0}>slide{1}</td><td>lorem</td></tr></table>")]
    [InlineData("<a href='/{1}'>shown <span{0}>slide{1} lorem</span></a>")]
    [InlineData("<p><code>shown<i{0}> slide{1} <a href='/{1}'{0}>lorem</a> ipsum</i></code></p>")]
    [InlineData("<pre>shown <i{0}>slide{1}\n  lorem</i></pre>")]
    [InlineData("<a href='/{1}'><pre>shown <i{0}> slide{1} </i></pre></a>")]
    [InlineData("<table><tr><td><pre>shown <i{0}> slide{1} </i></pre></td></tr></table>")]
    public async Task ProcessAsync_WhatIsHiddenInOneWindowAndShownInTheNext_MovesNothing(string slide)
    {
        var slides = Enumerable.Range(1, 12).ToList();
        var all = await windowsAsync(_ => false);
        var odd = await windowsAsync(i => i % 2 == 1);
        var even = await windowsAsync(i => i % 2 == 0);

        odd.ShouldBe(all);
        even.ShouldBe(all);
        all.Count.ShouldBeGreaterThan(3);

        // Where each window begins, and what it holds without its marks.
        async Task<List<(int From, string Read)>> windowsAsync(Func<int, bool> isHidden)
        {
            var html = "<html><body>" + string.Concat(slides.Select(i =>
                string.Format(slide, isHidden(i) ? $" {PageMarks.Hidden}" : "", i))) + "</body></html>";
            var windows = new List<(int From, string Read)>();
            for (int? offset = 0; offset is { } from;)
            {
                var window = await HtmlProcessor.ProcessAsync(
                    new BrowseRequest("t", "http://example.com/", MaxLength: 70, Offset: from) { Caller = JudgmentCaller.None },
                    html, CancellationToken.None);
                windows.Add((from, Regex.Replace(window.Content!, @"\[hidden: ((?:[^\[\]]|\[[^\[\]]*\])*)\]", "$1")));
                offset = window.NextOffset;
            }

            return windows;
        }
    }

    // However the page is read: whole, the part a selector names, or the article taken out of it.
    [Theory]
    [InlineData(null, false)]
    [InlineData("article", false)]
    [InlineData("article *", false)]
    [InlineData(null, true)]
    public async Task ProcessAsync_WhatThePageHidesAndSetsApart_IsToldInEveryReading(string? selector, bool readability)
    {
        var html = $"""
            <html><body><nav><a href="/">Home</a></nav><article><h1>Coats</h1>
            <p>{string.Join(" ", Enumerable.Repeat("A warm coat, for a cold month.", 40))}</p>
            <p><span {PageMarks.Apart}="space">2</span><span {PageMarks.Apart}="space">450 €</span>
            <span {PageMarks.Hidden} hidden>Sold out</span> Available</p>
            <div {PageMarks.Hidden} style="color: red; display: none"><p {PageMarks.Hidden}>Only in the shop, which is closed on Sundays, and on Mondays too.</p></div>
            </article></body></html>
            """;
        var request = new BrowseRequest("t", "http://example.com/", selector, MaxLength: 100_000, UseReadability: readability)
        {
            Caller = JudgmentCaller.None
        };

        var read = (await HtmlProcessor.ProcessAsync(request, html, CancellationToken.None)).Content.ShouldNotBeNull();

        read.ShouldContain("2 450 €");
        read.ShouldContain("[hidden: Sold out] Available");
        read.ShouldContain("[hidden: Only in the shop, which is closed on Sundays, and on Mondays too.]");
    }

    // The page an action led to is told by its beginning, read as a browse of it would be: its own part, where it
    // names one that says anything.
    [Theory]
    [InlineData("<nav>Sitemap</nav><main></main><main><h1>Thank you</h1><p>Order <a href='https://shop.test/o/4471?utm_source=x'>4471</a></p></main>", "# Thank you\n\nOrder [4471](/o/4471)")]
    [InlineData("<nav>Sitemap</nav><main data-ziggurat-hidden>Loading</main><p>Thank you</p>", "Sitemap\n\n[hidden: Loading]\n\nThank you")]
    public void OpeningOf_APage_IsReadAsABrowseReadsIt(string body, string read)
    {
        var opening = HtmlProcessor.OpeningOf($"<html><head><title>Shop</title></head><body>{body}</body></html>", new Uri("https://shop.test/placed"));

        opening.Title.ShouldBe("Shop");
        opening.Text.ShouldBe(read);
        opening.Truncated.ShouldBeFalse();
    }

    // What came of the action is what the page shows: a closed menu before it would be all the opening held.
    [Fact]
    public void OpeningOf_ALongHiddenPart_IsToldByItsFirstWords()
    {
        var menu = string.Join(" ", Enumerable.Range(1, 900).Select(i => $"Brand{i}"));

        var opening = HtmlProcessor.OpeningOf(
            $"<html><body><div {PageMarks.Hidden}>{menu}</div><p>3 results</p><p>{string.Join(" ", Enumerable.Repeat("Coat", 900))}</p></body></html>", null);

        opening.Text.ShouldStartWith("[hidden: Brand1 Brand2 ");
        opening.Text.IndexOf("…]\n\n3 results", StringComparison.Ordinal).ShouldBeInRange(1, 200);
        opening.Truncated.ShouldBeTrue();
        opening.Text.Length.ShouldBeLessThanOrEqualTo(PageOpening.MaxLength);
        opening.Text.ShouldEndWith("Coat");
    }

    [Fact]
    public async Task ProcessAsync_APageThatFitsWhole_HasNoNextOffset()
    {
        var html = "<html><body><p>All of it.</p></body></html>";
        var request = new BrowseRequest(SessionId: "t", Url: "http://example.com/") { Caller = JudgmentCaller.None };

        var result = await HtmlProcessor.ProcessAsync(request, html, CancellationToken.None);

        result.Truncated.ShouldBeFalse();
        result.NextOffset.ShouldBeNull();
    }

    [Fact]
    public async Task ProcessAsync_WithOffsetBeyondContent_ReturnsEmptyContent()
    {
        // Arrange
        var html = """
                   <!DOCTYPE html>
                   <html>
                   <head><title>Test</title></head>
                   <body><p>Short content</p></body>
                   </html>
                   """;
        var request = new BrowseRequest(SessionId: "test", Url: "http://example.com/test", Offset: 100000) { Caller = JudgmentCaller.None };

        // Act
        var result = await HtmlProcessor.ProcessAsync(request, html, CancellationToken.None);

        // Assert
        result.Content.ShouldBe("");
    }

    [Fact]
    public async Task ProcessAsync_WithControlCharacters_StripsInvalidChars()
    {
        // Arrange - Content with control characters that break LLM APIs (422)
        // ReSharper disable VariableLengthStringHexEscapeSequence
        var html = "<!DOCTYPE html><html><head><title>Test</title></head><body>" +
                   "<p>Normal text</p>" +
                   "<p>Has\x00null\x01and\x02control\x1Fchars</p>" +
                   "<p>Tabs\tand\nnewlines are fine</p>" +
                   "</body></html>";
        var request = new BrowseRequest(SessionId: "test", Url: "http://example.com/test") { Caller = JudgmentCaller.None };

        // Act
        var result = await HtmlProcessor.ProcessAsync(request, html, CancellationToken.None);

        // Assert
        result.Content.ShouldNotBeNull();
        result.Content.ShouldContain("Normal text");
        var invalidChars = result.Content!.Where(c => c < ' ' && c != '\t' && c != '\n' && c != '\r').ToList();
        invalidChars.ShouldBeEmpty($"Content contains invalid control characters: {string.Join(", ", invalidChars.Select(c => $"U+{(int)c:X4}"))}");
    }

    // Reddit's comments live in <shreddit-comment> custom elements, which readability scores as
    // non-content, so on a real 1.1MB thread it picked the cookie notice -- the densest block of
    // ordinary prose on the page -- as the article and returned 625 characters of consent text with
    // no comments. The pre-existing fallback only fires when readability returns nothing at all,
    // and this returns something, confidently. Four browses in production came back this way and
    // the agent reported it could not see the comments because of a consent wall, when they had
    // been in the DOM the whole time.
    //
    // The bounds come from measuring real captures rather than taste. Falling back needs all three,
    // because no single one separates the cases:
    //   reddit  /anime   625 chars of 133627 (0.47%)  <- must fall back
    //   reddit  /nvidia  657 chars of 117547 (0.56%)  <- must fall back
    //   arstechnica      977 chars of  59950 (1.63%)  <- thin but correct, must be kept
    //   bbc news        8116 chars of 105496 (7.69%)  <- must be kept
    [Theory]
    // A production failure.
    [InlineData(625, 133627, true)]
    // A thin-but-correct extraction that must survive.
    [InlineData(977, 59950, false)]
    // A small page is not evidence of a bad extraction: with little text anywhere, a short
    // article is simply the whole story.
    [InlineData(200, 900, false)]
    public void ReadabilityExtractionLooksTruncated_SeparatesFailedExtractionsFromThinOnes(
        int extractedLength, int bodyLength, bool expected)
    {
        HtmlProcessor.ReadabilityExtractionLooksTruncated(extractedLength, bodyLength)
            .ShouldBe(expected);
    }

    // A shop's product page: readability settles on a stray blob, so the browse falls back — and
    // the whole body led with ten thousand characters of navigation before the first fact of the
    // product (amazon.es, 2026-12-03). The page names its content with a main landmark; the
    // fallback reads that, and the navigation around it stays out.
    [Fact]
    public void ReadabilityFallback_ReadsTheMainLandmarkRatherThanTheWholeBody()
    {
        var facts = string.Join("", Enumerable.Range(0, 40).Select(i => $"<li>Feature {i}: tempered glass, nine H hardness</li>"));
        var html = $"""
                    <!DOCTYPE html>
                    <html><head><title>Screen protector</title></head>
                    <body>
                      <header><nav><ul>{_departments}</ul></nav></header>
                      <div id="dp-container" role="main">
                        <span id="productTitle">Screen protector for the X500 Pro Max</span>
                        <div id="availability"><span>Temporarily out of stock.</span></div>
                        <ul>{facts}</ul>
                      </div>
                      <footer><ul>{_departments}</ul></footer>
                    </body></html>
                    """;

        var content = FallBack(html).Content.ShouldNotBeNull();

        content.ShouldStartWith("Screen protector for the X500 Pro Max", Case.Sensitive, content[..Math.Min(300, content.Length)]);
        content.ShouldContain("Temporarily out of stock.");
        content.ShouldNotContain("Department number");
    }

    // A main landmark too thin to be the content (a hero banner) is not trusted over the body, and
    // neither is one of several: the page has not said which is its content.
    [Theory]
    [InlineData("<main><h1>Welcome</h1></main>")]
    [InlineData("<main>{0}</main><div role=\"main\">{0}</div>")]
    public void ReadabilityFallback_ANotSingleOrThinMainLandmark_LeavesTheWholeBody(string landmarks)
    {
        var prose = string.Concat(Enumerable.Repeat("A sentence of real content about the product. ", 30));
        var html = $"<!DOCTYPE html><html><body><nav><ul>{_departments}</ul></nav>{string.Format(landmarks, prose)}</body></html>";

        FallBack(html).Content.ShouldNotBeNull().ShouldContain("Department number 1");
    }

    // A landmark nested in another is part of it, not a second one.
    [Fact]
    public void ReadabilityFallback_ANestedMainLandmark_IsPartOfTheOuterOne()
    {
        var prose = string.Concat(Enumerable.Repeat("A sentence of real content about the product. ", 30));
        var html = $"<!DOCTYPE html><html><body><nav><ul>{_departments}</ul></nav><main><div role=\"main\">{prose}</div></main></body></html>";

        var content = FallBack(html).Content.ShouldNotBeNull();

        content.ShouldContain("A sentence of real content");
        content.ShouldNotContain("Department number");
    }

    private static readonly string _departments =
        string.Join("", Enumerable.Range(0, 50).Select(i => $"<li><a href=\"/d{i}\">Department number {i}</a></li>"));

    private static HtmlProcessingResult FallBack(string html) =>
        HtmlProcessor.ProcessMainOrBody(
            new BrowseRequest(SessionId: "test", Url: "https://shop.example/dp/X", UseReadability: true) { Caller = JudgmentCaller.None },
            new AngleSharp.Html.Parser.HtmlParser().ParseDocument(html));

    [Fact]
    public async Task ProcessAsync_ASelectorThatIsNotCss_SaysSo_RatherThanThrowTheParsersStack()
    {
        var request = new BrowseRequest("test", "https://example.com/", Selector: "table:has-text(\"Update\")")
        {
            Caller = JudgmentCaller.None
        };

        var result = await HtmlProcessor.ProcessAsync(
            request, "<html><body><table><tr><td>Update</td></tr></table></body></html>", CancellationToken.None);

        result.IsPartial.ShouldBeTrue();
        result.ErrorMessage.ShouldNotBeNull().ShouldContain("is not a CSS selector");
    }
}