using AngleSharp.Html.Parser;
using Domain.Contracts;
using Domain.Judgments;
using Infrastructure.HtmlProcessing;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public class HtmlConverterTests
{
    // The button case flattens its subtree to text, and text is not where a picture survives — the
    // same hole the anchor case was given ListImagesWithin for. An image-only button (a gallery
    // thumbnail, an icon that opens a viewer) otherwise loses its entry and its ref with it.
    [Fact]
    public void Convert_AnImageInsideAButton_IsStillListed()
    {
        var markdown = Read(
            """<html><body><button><img src="/thumb.jpg" alt="Vista de la sala" data-img-w="300" data-img-h="300" data-img-ref="i-4"></button></body></html>""");

        markdown.ShouldContain("i-4");
        markdown.ShouldContain("Vista de la sala");
    }

    // TextContent keeps the markup's own newlines and indentation, so a button written across
    // several lines marked up as a multi-line block: the marker has to read as one thing.
    [Fact]
    public void Convert_AButtonWrittenAcrossLines_IsMarkedOnOneLine()
    {
        var markdown = Read(
            "<html><body><button>\n  <span>Icono</span>\n  Comprar ahora\n</button></body></html>");

        markdown.ShouldContain("[button: Icono Comprar ahora]");
    }

    [Fact]
    public void Convert_HtmlDeclaresLegacyCharset_PreservesUnicodeAccents()
    {
        // Convert(string) backs the readability path. The input is an already-decoded Unicode
        // string; it must not be re-decoded through any <meta charset> in the markup, which would
        // double-encode accents (é -> Ã©) on pages declaring a legacy charset.
        var html = """
                   <html>
                   <head><meta charset="ISO-8859-15"></head>
                   <body><p>El miércoles en Cáceres, máxima 30°C.</p></body>
                   </html>
                   """;

        var markdown = Read(html);

        markdown.ShouldNotContain("Ã");
        markdown.ShouldNotContain("Â");
        markdown.ShouldContain("miércoles");
        markdown.ShouldContain("Cáceres");
        markdown.ShouldContain("30°C");
    }

    // Two things a person sees apart are read apart: the space between them is a text of its own, and was dropped
    // as empty, so "2 at 450 €" was read as "2450 €".
    [Theory]
    [InlineData("<p><span>2</span> <span>450 €</span></p>", "2 450 €")]
    [InlineData("<p><span>2</span>\n   <span>450 €</span></p>", "2 450 €")]
    [InlineData("<p><b>Lunes</b> <i>12:30</i></p>", "**Lunes** *12:30*")]
    [InlineData("<p>De<b> lunes </b>a viernes</p>", "De **lunes** a viernes")]
    [InlineData("<p><a href='/1'>uno</a> <a href='/2'>dos</a></p>", "[uno](/1) [dos](/2)")]
    [InlineData("<p><a href='/1'>uno </a><a href='/2'>dos</a></p>", "[uno](/1) [dos](/2)")]
    [InlineData("<select><option>S</option><option>M</option></select>", "S M")]
    [InlineData("<form>Name</form><form>City</form>", "Name\n\nCity")]
    [InlineData("<p>uno<b></b> dos</p>", "uno dos")]
    [InlineData("<p>one line\n   of the markup</p>", "one line of the markup")]
    [InlineData("<p>escribe &amp;lt;br&amp;gt;</p>", "escribe &lt;br&gt;")]
    public void WhatStandsApartOnThePage_IsReadApart(string markup, string read) => Read(markup).ShouldBe(read);

    // What a link holds is its name, on one line, whatever it is made of.
    [Theory]
    [InlineData("<a href='/p'><h3>Abrigo</h3><p>450 €</p></a>", "[Abrigo 450 €](/p)")]
    [InlineData("<a href='/1'><div>uno</div></a><a href='/2'><div>dos</div></a>", "[uno](/1)\n\n[dos](/2)")]
    [InlineData("<button>Añadir<br>a la cesta</button>", "[button: Añadir a la cesta]")]
    public void ALinkOrAButton_IsNamedOnOneLine(string markup, string read) => Read(markup).ShouldBe(read);

    // A cell is one line of its row, its own lines with <br> between them.
    [Theory]
    [InlineData("10<br>20", "10<br>20")]
    [InlineData("<div>10</div><div>20</div>", "10<br>20")]
    [InlineData("<p>10</p>\n<p>20</p>", "10<br>20")]
    [InlineData("<ul><li>10</li><li>20</li></ul>", "- 10<br>- 20")]
    [InlineData("<a href='/p'>Abrigo</a> 450 €", "[Abrigo](/p) 450 €")]
    [InlineData("<b>10</b> <h3>20</h3>", "10<br>20")]
    [InlineData("a|b", "a\\|b")]
    [InlineData("<table><tr><td>a</td><td>b</td></tr><tr><td>c</td></tr></table>", "a \\| b<br>c")]
    [InlineData("<pre>one\ntwo</pre>", "one<br>two")]
    [InlineData("Sala <img alt='Vista' data-img-w='300' data-img-h='300' data-img-ref='i-4'> este", "Sala [image i-4: Vista] este")]
    public void ACell_IsReadOnOneLine_WithItsLinksItsPicturesAndItsLines(string cell, string read) =>
        Read($"<table><tr><th>A</th><th>B</th></tr><tr><td>1</td><td>{cell}</td></tr></table>")
            .ShouldBe($"| A | B |\n| --- | --- |\n| 1 | {read} |");

    [Fact]
    public void ATable_SaysItsCaption_AndNoEmptyRow() =>
        Read("<table><caption>Precios</caption><tr><td></td><td> </td></tr><tr><td>Abrigo</td><td>450 €</td></tr></table>")
            .ShouldBe("Precios\n\n| Abrigo | 450 € |\n| --- | --- |");

    [Fact]
    public void AQuote_KeepsItsLinksItsParagraphsAndItsPictures() =>
        Read("""
             <blockquote><p>Lo dice <a href="/boe">el BOE</a></p>
             <p>y <img alt="Portada" data-img-w="300" data-img-h="300" data-img-ref="i-1"></p></blockquote>
             """)
            .ShouldBe("> Lo dice [el BOE](/boe)\n>\n> y [image i-1: Portada]");

    // Each pair is often in a wrapper of its own, which took the whole list with it.
    [Theory]
    [InlineData("<dl><dt>Peso</dt><dd>2 kg</dd><dt>Color</dt><dd><a href='/azul'>azul</a></dd></dl>")]
    [InlineData("<dl><div><dt>Peso</dt><dd>2 kg</dd></div><div><dt>Color</dt><dd><p><a href='/azul'>azul</a></p></dd></div></dl>")]
    public void ADefinitionList_IsRead_HoweverItsPairsAreWrapped(string markup) =>
        Read(markup).Replace("\n\n", "\n").ShouldBe("**Peso**\n: 2 kg\n**Color**\n: [azul](/azul)");

    [Theory]
    [InlineData("<pre>a\n\n\n\n  b</pre>", "```\na\n\n\n\n  b\n```")]
    [InlineData("<pre>a<br>b</pre>", "```\na\nb\n```")]
    [InlineData("<pre><code><div>a</div><div>b</div></code></pre>", "```\na\nb\n```")]
    [InlineData("<p>run <code>dotnet\n  test</code> now</p>", "run `dotnet test` now")]
    public void Code_KeepsTheLinesItIsShownIn(string markup, string read) => Read(markup).ShouldBe(read);

    // How a reference names its types and its parameters, in a table's cell as often as not.
    [Theory]
    [InlineData("<p>a <code><a href='/foo'>Foo</a></code> b</p>", "a [`Foo`](/foo) b")]
    [InlineData("<p><code><span>List</span>&lt;<a href='/foo'>Foo</a>&gt;</code></p>", "`List<`[`Foo`](/foo)`>`")]
    [InlineData("<table><tr><td><code><a href='/foo'>Foo</a></code></td></tr></table>", "| [`Foo`](/foo) |\n| --- |")]
    [InlineData("<p><a href='/foo'><code>Foo</code></a></p>", "[Foo](/foo)")]
    public void CodeThatIsALink_KeepsItsAddress(string markup, string read) => Read(markup).ShouldBe(read);

    [Theory]
    [InlineData("<pre>a{0}\nb</pre>", "```\na\nb\n```\n\n[image i-1: Portada]")]
    [InlineData("<p><code>a{0}</code></p>", "`a` [image i-1: Portada]")]
    public void APictureInCode_IsListed(string markup, string read) =>
        Read(string.Format(markup, "<img alt='Portada' data-img-w='300' data-img-h='300' data-img-ref='i-1'>")).ShouldBe(read);

    [Theory]
    [InlineData("<ul><li>uno</li><li><p>dos</p></li><li></li></ul>", "- uno\n- dos")]
    [InlineData("<ul><li><div>uno</div></li><li><div>dos</div></li></ul>", "- uno\n- dos")]
    [InlineData("<ul><li>uno<ol><li>dos</li></ol></li><li>tres</li></ul>", "- uno\n  1. dos\n- tres")]
    [InlineData("<p>uno<br>dos<br><br>tres</p>", "uno  \ndos\n\ntres")]
    [InlineData("<h2><span> Título </span></h2><h3></h3><p>texto</p>", "## Título\n\ntexto")]
    public void ListsLinesAndHeadings_AreReadAsTheyAreShown(string markup, string read) => Read(markup).ShouldBe(read);

    // A browse of one part names it by a selector, and that part is read as it would be within its page.
    [Theory]
    [InlineData("table", "<table><tr><td>Abrigo</td><td>450 €</td></tr></table>", "| Abrigo | 450 € |\n| --- | --- |")]
    [InlineData("tr", "<table><tr><td>Abrigo</td><td>450 €</td></tr></table>", "| Abrigo | 450 € |")]
    [InlineData("a", "<p>ver <a href='/p'>Abrigo</a></p>", "[Abrigo](/p)")]
    [InlineData("ul", "<ul><li>uno</li></ul>", "- uno")]
    [InlineData("td", "<table><tr><td><b>Abrigo</b><br>450 €</td></tr></table>", "**Abrigo**  \n450 €")]
    public void APartOfAPage_IsReadAsItIsWithinIt(string selector, string markup, string read) =>
        HtmlConverter.Convert(new HtmlParser().ParseDocument(markup).QuerySelector(selector)!).ToString().ShouldBe(read);

    // What the page's styles set apart, marked on the copy that is read (PageCopy): a span is a line of its own or a
    // column of a row as often as a div is.
    [Theory]
    [InlineData("<div><span data-ziggurat-apart='space'>2</span><span data-ziggurat-apart='space'>450 €</span></div>", "2 450 €")]
    [InlineData("<p><span data-ziggurat-apart='line'>Lunes</span><span data-ziggurat-apart='line'>12:30</span></p>", "Lunes\n12:30")]
    [InlineData("<p><b data-ziggurat-apart='line'>Lunes</b><a href='/l' data-ziggurat-apart='line'>12:30</a></p>", "**Lunes**\n[12:30](/l)")]
    [InlineData("<p>a<i data-ziggurat-apart='space-after'>b</i>c</p>", "a*b* c")]
    [InlineData("<p>a<i data-ziggurat-apart='space-before'>b</i>c</p>", "a *b*c")]
    [InlineData("<a href='/p'><span data-ziggurat-apart='line'>Abrigo</span><span data-ziggurat-apart='line'>450 €</span></a>", "[Abrigo 450 €](/p)")]
    [InlineData("<h1><span data-ziggurat-apart='line'>Gran</span><span data-ziggurat-apart='line'>venta</span></h1>", "# Gran venta")]
    [InlineData("<table><tr><td><span data-ziggurat-apart='line'>a</span><span data-ziggurat-apart='line'>b</span></td></tr></table>", "| a<br>b |\n| --- |")]
    [InlineData("<pre><code><span data-ziggurat-apart='line'>a</span><span data-ziggurat-apart='line'>b</span></code></pre>", "```\na\nb\n```")]
    [InlineData("<p>H<sub>2</sub>O</p>", "H2O")]
    public void WhatTheStylesSetApart_IsReadApart(string markup, string read) => Read(markup).ShouldBe(read);

    // In code too, whose every other space and line is as it was written.
    [Theory]
    [InlineData("<p>run <code><span data-ziggurat-apart='space'>npm</span><span data-ziggurat-apart='space'>install</span></code></p>", "run `npm install`")]
    [InlineData("<p>run <code><span data-ziggurat-apart='line'>npm install</span></code></p>", "run `npm install`")]
    [InlineData("<p>run <code><span data-ziggurat-apart='line'>npm install</span><span data-ziggurat-apart='line'>npm start</span></code></p>", "run\n\n```\nnpm install\nnpm start\n```")]
    [InlineData("<p>run <code><span data-ziggurat-apart='space'>npm</span><a data-ziggurat-apart='space' href='/i'>install</a></code></p>", "run `npm` [`install`](/i)")]
    [InlineData("<pre><div data-ziggurat-apart='line'><span data-ziggurat-apart='space'>1</span><span data-ziggurat-apart='space'>npm install</span></div><div data-ziggurat-apart='line'><span data-ziggurat-apart='space'>2</span><span data-ziggurat-apart='space'>npm start</span></div></pre>", "```\n1 npm install\n2 npm start\n```")]
    [InlineData("<pre><span data-ziggurat-apart='space'>1</span><span data-ziggurat-apart='space'>a</span>\n<span data-ziggurat-apart='space'>2</span><span data-ziggurat-apart='space'>  b</span></pre>", "```\n1 a\n2  b\n```")]
    [InlineData("<pre><span data-ziggurat-apart='line'>a</span>\n<span data-ziggurat-apart='line'></span>\n<span data-ziggurat-apart='line'>b</span></pre>", "```\na\n\nb\n```")]
    [InlineData("<pre><span data-ziggurat-apart='line'>a</span><span data-ziggurat-apart='line'><br></span><span data-ziggurat-apart='line'>b</span></pre>", "```\na\n\nb\n```")]
    [InlineData("<pre><span data-ziggurat-apart='space'>1\n2</span><span data-ziggurat-apart='space'>a\n  b</span></pre>", "```\n1\n2\na\n  b\n```")]
    [InlineData("<pre><span data-ziggurat-apart='space'>uno</span><span data-ziggurat-apart='space' data-ziggurat-hidden>dos</span></pre>", "```\nuno [hidden: dos]\n```")]
    public void WhatTheStylesSetApartInCode_IsReadApart(string markup, string read) => Read(markup).ShouldBe(read);

    // Text the page does not show is read and marked, once for all of a part: every element of one carries the mark.
    [Theory]
    [InlineData("<p><span data-ziggurat-hidden data-ziggurat-apart='space'>Agotado</span><span>Disponible</span></p>", "[hidden: Agotado] Disponible")]
    [InlineData("<p>uno <b data-ziggurat-hidden>dos</b> tres</p>", "uno [hidden: **dos**] tres")]
    [InlineData("<p><b>uno <i data-ziggurat-hidden>dos</i></b> tres</p>", "**uno [hidden: *dos*]** tres")]
    [InlineData("<p><b><span data-ziggurat-hidden>uno</span></b></p>", "**[hidden: uno]**")]
    [InlineData("<ul data-ziggurat-hidden><li data-ziggurat-hidden>uno</li><li data-ziggurat-hidden>dos</li></ul><p>tres</p>", "[hidden: - uno\n- dos]\n\ntres")]
    [InlineData("<ul><li>uno</li><li data-ziggurat-hidden>dos</li><li data-ziggurat-hidden>tres</li></ul>", "- uno\n[hidden: - dos\n- tres]")]
    [InlineData("<ul><li>uno<p data-ziggurat-hidden>dos</p></li><li>tres</li></ul>", "- uno\n\n[hidden: dos]\n- tres")]
    [InlineData("<h2 data-ziggurat-hidden>uno</h2><p data-ziggurat-hidden>dos</p>", "[hidden: ## uno\n\ndos]")]
    [InlineData("<div data-ziggurat-hidden> <span data-ziggurat-hidden></span></div><p>uno</p>", "uno")]
    [InlineData("<div data-ziggurat-hidden>uno <i data-ziggurat-hidden='no'>dos</i> tres</div>", "[hidden: uno] *dos* [hidden: tres]")]
    [InlineData("<div data-ziggurat-hidden><table><tr data-ziggurat-hidden><td data-ziggurat-hidden>a</td></tr></table></div>", "[hidden: | a |\n| --- |]")]
    [InlineData("<blockquote>uno <i data-ziggurat-hidden>dos</i></blockquote>", "> uno [hidden: *dos*]")]
    [InlineData("<pre>uno <i data-ziggurat-hidden>dos</i></pre>", "```\nuno [hidden: dos]\n```")]
    [InlineData("<p><code>uno<i data-ziggurat-hidden> dos</i></code></p>", "`uno [hidden: dos]`")]
    [InlineData("<p><code>uno <a href='/d' data-ziggurat-hidden>dos</a></code></p>", "`uno` [hidden: [`dos`](/d)]")]
    [InlineData("<pre><i data-ziggurat-hidden>uno <b data-ziggurat-hidden='no'>dos</b></i></pre>", "```\n[hidden: uno] dos\n```")]
    public void WhatThePageHides_IsReadAndMarked_OnceForEachPart(string markup, string read) => Read(markup).ShouldBe(read);

    // In a name and in a cell as anywhere else.
    [Theory]
    [InlineData("<a href='/p'>Abrigo <i data-ziggurat-hidden>agotado</i></a>", "[Abrigo [hidden: agotado]](/p)")]
    [InlineData("<a href='/p' data-ziggurat-hidden>Abrigo <i data-ziggurat-hidden>agotado</i></a>", "[hidden: [Abrigo agotado](/p)]")]
    [InlineData("<button><i data-ziggurat-hidden>Cargando</i> Pagar</button>", "[button: [hidden: Cargando] Pagar]")]
    [InlineData(
        "<table><tr><td>a</td><td data-ziggurat-hidden>b</td></tr><tr data-ziggurat-hidden><td data-ziggurat-hidden>c</td><td data-ziggurat-hidden>d</td></tr>"
        + "<tr data-ziggurat-hidden><td data-ziggurat-hidden>e</td></tr></table>",
        "| a | [hidden: b] |\n| --- | --- |\n[hidden: | c | d |\n| e |]")]
    public void WhatIsHiddenInANameOrACell_IsMarkedThere(string markup, string read) => Read(markup).ShouldBe(read);

    // A part named by a selector may be hidden by what is around it.
    [Fact]
    public void APartOfWhatIsHidden_IsReadAsHidden() =>
        HtmlConverter.Convert(new HtmlParser().ParseDocument("<nav data-ziggurat-hidden><a href='/x'>Tienda</a></nav>").QuerySelector("a")!)
            .ToString().ShouldBe("[hidden: [Tienda](/x)]");

    // A link with no words is named by what it says of itself, or by its picture: unnamed, its address went unread.
    [Theory]
    [InlineData("<a href='/p/1'><img alt='Shoe' data-img-w='300' data-img-h='300' data-img-ref='i-1'></a>", "[image i-1: Shoe](/p/1)")]
    [InlineData("<a href='/p/1' aria-label='Shoe'><img alt='Shoe' data-img-w='300' data-img-h='300' data-img-ref='i-1'></a>", "[image i-1: Shoe](/p/1)")]
    [InlineData("<a href='/p/1'><img alt='Front' data-img-w='300' data-img-h='300' data-img-ref='i-1'><img alt='Back' data-img-w='300' data-img-h='300' data-img-ref='i-2'></a>", "[image i-1: Front](/p/1) [image i-2: Back]")]
    [InlineData("<a href='/p/1' aria-label='Shoe, 450 €'><img alt='Shoe' data-img-w='300' data-img-h='300' data-img-ref='i-1'></a>", "[Shoe, 450 €](/p/1) [image i-1: Shoe]")]
    [InlineData("<a href='/p/1'><img alt='Shoe' data-img-w='300' data-img-h='300' data-img-ref='i-1'>450 €</a>", "[450 €](/p/1) [image i-1: Shoe]")]
    [InlineData("<table><tr><td><a href='/p/1'><img alt='Shoe' data-img-w='300' data-img-h='300' data-img-ref='i-1'></a></td></tr></table>", "| [image i-1: Shoe](/p/1) |\n| --- |")]
    [InlineData("<p data-ziggurat-hidden><a href='/p/1' data-ziggurat-hidden><img alt='Shoe' data-img-w='300' data-img-h='300' data-img-ref='i-1'></a></p>", "[hidden: [image i-1: Shoe](/p/1)]")]
    [InlineData("<a href='/cart' aria-label='Cart'><i></i></a>", "[Cart](/cart)")]
    [InlineData("<a href='/cart' aria-label='Cart'>2</a>", "[2](/cart)")]
    [InlineData("<b id='c'>Your\n cart</b> <a href='/cart' aria-labelledby='none c'></a>", "**Your cart** [Your cart](/cart)")]
    [InlineData("<a href='/cart'><img src='/icon.png' alt='Cart'></a>", "[Cart](/cart)")]
    [InlineData("<a href='/cart' title='Cart'><img src='/icon.png' alt=''></a>", "[Cart](/cart)")]
    [InlineData("<a href='/cart'><svg><title>Cart</title><path d='M0 0'></path></svg></a>", "[Cart](/cart)")]
    [InlineData("<a href='/cart'><svg aria-label='Cart'><path d='M0 0'></path></svg></a>", "[Cart](/cart)")]
    [InlineData("<a href='/cart'><svg><path d='M0 0'></path></svg></a>", "")]
    [InlineData("<a href='/cart'><svg><title>Cart</title></svg>2 items</a>", "[2 items](/cart)")]
    [InlineData("<a aria-label='Up here'></a>", "")]
    public async Task ALinkWithNoWords_IsNamedByWhatItSaysOfItself_AndKeepsItsAddress(string markup, string read) =>
        (await HtmlProcessor.ProcessAsync(
            new BrowseRequest("t", "http://example.com/") { Caller = JudgmentCaller.None },
            $"<html><body>{markup}</body></html>", CancellationToken.None)).Content.ShouldBe(read);

    private static string Read(string markup) => HtmlConverter.Convert(markup).ToString();
}