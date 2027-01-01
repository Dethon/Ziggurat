using Infrastructure.HtmlProcessing;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public class MailHtmlTests
{
    [Fact]
    public void AMessage_IsReadAsAPersonWouldSeeIt() =>
        Read("""
             <p>Hola <b>Ana</b>:</p><p>Tu factura<br>ya está &nbsp;aquí.</p>
             <ul><li>Luz</li><li>Gas</li></ul>
             <p><a href="https://contoso.example/f?id=1&amp;x=(2)">Verla</a> <a href="mailto:ayuda@contoso.example">Escríbenos</a></p>
             """).ShouldBe(
            """
            Hola **Ana**:

            Tu factura  
            ya está aquí.

            - Luz
            - Gas

            [Verla](https://contoso.example/f?id=1&x=%282%29) [Escríbenos](mailto:ayuda@contoso.example)
            """);

    // Laid out in tables within tables, as every newsletter is.
    [Fact]
    public void ATableThatOnlyPlacesThings_IsReadAsWhatIsInIt()
    {
        var read = Read("""
            <table width="100%"><tr><td align="center"><table><tr><td><h1>Rebajas</h1></td></tr>
              <tr><td>Hasta el jueves</td></tr>
              <tr><td><table role="presentation"><tr><td>4</td><td>8</td><td>1</td></tr></table></td></tr>
              <tr><td><table><tr><th>Concepto</th><th>Importe</th></tr><tr><td>Luz</td><td>12,50 €</td></tr></table></td></tr>
            </table></td></tr></table>
            """);

        read.ShouldBe(
            """
            # Rebajas

            Hasta el jueves

            4 8 1

            | Concepto | Importe |
            | --- | --- |
            | Luz | 12,50 € |
            """);
    }

    [Theory]
    [InlineData("""<p class="gone">oculto</p>""")]
    [InlineData("""<p style="display:none">oculto</p>""")]
    [InlineData("""<p hidden>oculto</p>""")]
    [InlineData("""<p class="white">oculto</p>""")]
    [InlineData("""<p style="color:#fefefe">oculto</p>""")]
    [InlineData("""<font color="white">oculto</font>""")]
    [InlineData("""<p style="color:transparent">oculto</p>""")]
    [InlineData("""<p style="color:rgba(0,0,0,0.05)">oculto</p>""")]
    [InlineData("""<table bgcolor="#102030"><tr><td style="color:#112233">oculto</td></tr></table>""")]
    [InlineData("""<p style="font-size:0">oculto</p>""")]
    [InlineData("""<p style="font-size:1px;line-height:1px">oculto</p>""")]
    [InlineData("""<p style="opacity:0"><span style="opacity:1">oculto</span></p>""")]
    [InlineData("""<p style="visibility:hidden">oculto</p>""")]
    [InlineData("""<div style="max-height:0;overflow:hidden">oculto</div>""")]
    [InlineData("""<div style="position:absolute;left:-9999px">oculto</div>""")]
    [InlineData("""<p style="text-indent:-9999px">oculto</p>""")]
    public void WordsItHides_AreMarked(string hidden)
    {
        var read = Read($"<style>.gone{{display:none}} .white{{color:#fff}}</style><p>Hola</p>{hidden}<p>Adiós</p>");

        read.ShouldBe("Hola\n\n[hidden: oculto]\n\nAdiós");
    }

    // What pads the preview in an inbox is as unseen as the words before it.
    [Fact]
    public void ItsPreviewsPadding_IsNoneOfIt() =>
        Read("<div style=\"display:none\">Tu pedido llega hoy&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;\n &#8199;&shy;</div><p>Hola</p>")
            .ShouldBe("[hidden: Tu pedido llega hoy]\n\nHola");

    [Theory]
    [InlineData("""<table bgcolor="#102030"><tr><td style="color:#fff">visto</td></tr></table>""")]
    [InlineData("""<div style="background:url(https://contoso.example/x.png)"><p style="color:#fff">visto</p></div>""")]
    [InlineData("""<style>@media (max-width:600px){.wide{display:none}}</style><p class="wide">visto</p>""")]
    [InlineData("""<div style="font-size:0"><span style="font-size:14px">visto</span></div>""")]
    [InlineData("""<div style="visibility:hidden"><span style="visibility:visible">visto</span></div>""")]
    [InlineData("""<div style="height:40px;overflow:hidden">visto</div>""")]
    public void WordsItShows_AreNot(string shown) => Read(shown).ShouldBe("visto");

    // Marks of a live page's own, which a sender could write to have their words told as they please.
    [Fact]
    public void ItsOwnMarks_SayNothing() =>
        Read("""
             <p style="display:none" data-ziggurat-hidden="no">oculto</p><table data-ziggurat-layout><tr><td>a</td><td>b</td></tr><tr><td>c</td><td>d</td></tr></table>
             <img data-img-ref="i-1" data-img-w="500" data-img-h="500" alt="foto">
             """)
            .ShouldBe("[hidden: oculto]\n\n| a | b |\n| --- | --- |\n| c | d |\n\n[image: foto]");

    [Fact]
    public void APicture_IsWhatItIsSaidToShow() =>
        Read("""
             <img src="https://contoso.example/pixel.gif" width="1" height="1"><p>Hola <img src="cid:logo" alt="Logotipo de [Contoso]"></p>
             <a href="https://contoso.example/"><img src="https://contoso.example/b.png" alt="Ver la oferta"></a>
             """).ShouldBe("Hola [image: Logotipo de (Contoso)]\n\n[Ver la oferta](https://contoso.example/)");

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,hola")]
    [InlineData("#top")]
    [InlineData("/relative")]
    [InlineData("file:///etc/passwd")]
    public void ALinkThatLeadsNowhereFromHere_IsItsName(string address) =>
        Read($"<p><a href=\"{address}\">Pulsa</a></p>").ShouldBe("Pulsa");

    [Theory]
    [InlineData("")]
    [InlineData("<html><head><title>x</title></head></html>")]
    [InlineData("<!-- nada -->")]
    public void OneThatSaysNothing_IsEmpty(string html) => Read(html).ShouldBe("");

    // Whoever writes a message chooses how it is nested, and this server reads everybody's.
    [Theory]
    [InlineData("<div>")]
    [InlineData("<b><i>")]
    [InlineData("<table><tr><td>")]
    [InlineData("<blockquote>")]
    [InlineData("<font color=red>")]
    public void OneNestedWithoutEnd_IsReadAllTheSame(string opening)
    {
        var html = string.Concat(Enumerable.Repeat(opening, 20_000 / opening.Length * 5)) + "fin";
        var clock = System.Diagnostics.Stopwatch.StartNew();

        Read(html).ShouldContain("fin");

        // Under a second by itself: this is for one that never ends, on however loaded a machine.
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromMinutes(1));
    }

    private static string Read(string html) => new MailHtml().AsMarkdown(html).ReplaceLineEndings("\n");
}