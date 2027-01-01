using Domain.Contracts;
using Infrastructure.HtmlProcessing;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public class DraftHtmlTests
{
    private readonly DraftHtml _html = new();

    // What people write in mail, and what a model writes: each is read back as it was written, to the letter.
    [Theory]
    [InlineData("Hola Ana:\n\nEl jueves me va bien.\n\nUn saludo,\nLuis")]
    [InlineData("Te paso **lo importante** y *lo otro*, ~~lo viejo~~ no.")]
    [InlineData("- uno\n- dos\n  - dos y medio\n- tres\n\nY sigue.")]
    [InlineData("1. primero\n2. segundo\n   - con detalle\n3. tercero")]
    [InlineData("3. empieza en tres\n4. y cuatro")]
    [InlineData("- suelto\n\n- y suelto\n\n  con más")]
    [InlineData("Mira https://example.com/a?b=1&c=2 y [la web](https://example.com/x), o escribe a <ana@example.com>.")]
    [InlineData("https://es.wikipedia.org/wiki/Niño_(fenómeno)")]
    [InlineData("www.example.com")]
    [InlineData("> citado\n> en dos líneas\n>\n> y otro párrafo\n\nMi respuesta.")]
    [InlineData("# Título\n\n## Otro\n\nTexto")]
    [InlineData("```python\nx = 1\n  y = `2`\n\n# no\n```")]
    [InlineData("Usa `git status` y ``a ` b``.")]
    [InlineData("| Qué | Cuánto |\n| --- | ---: |\n| Pan | 2 € |\n| Leche \\| nata | 3 € |")]
    [InlineData("Uno\n\n---\n\nDos")]
    [InlineData("3 * 4 = 12, y 5 * 2 = 10. Archivo mi_foto_1.jpg, #3, 100 % & más <3 [sic] ~20 €")]
    [InlineData("El 5. de mayo\n2 - 1 = 1")]
    [InlineData("🙂 Ñandú, «comillas» — raya… 日本")]
    [InlineData("")]
    public void WhatIsWritten_IsReadBackAsItWas(string markdown)
    {
        var html = _html.Begin(markdown, "");

        _html.Read(html).Own.ShouldBe(markdown);
        _html.Read(_html.Rewrite(html, "Otra cosa.")).ShouldBe(new DraftText("Otra cosa.", ""));
    }

    // Written another way it may be read in ours, drawn the same, and from then on it stays.
    [Theory]
    [InlineData("* a\n* b", "- a\n- b")]
    [InlineData("__fuerte__ y _suave_", "**fuerte** y *suave*")]
    [InlineData("dos  \nlíneas\\\ny tres", "dos\nlíneas\ny tres")]
    [InlineData("Título\n===", "# Título")]
    [InlineData("a\n\n\n\nb\n", "a\n\nb")]
    [InlineData("\\*no es\\* énfasis", "\\*no es\\* énfasis")]
    [InlineData("\\- no es lista", "\\- no es lista")]
    [InlineData("1\\. tampoco", "1\\. tampoco")]
    [InlineData("- a\n\n* b", "- a\n\n* b")]
    [InlineData("![logo](https://example.com/logo.png)", "[logo](https://example.com/logo.png)")]
    [InlineData("[la factura](attachments/factura.pdf)", "la factura")]
    [InlineData("&amp;nbsp; se escribe así", "\\&nbsp; se escribe así")]
    public void WrittenAnotherWay_ItSettles(string markdown, string settled)
    {
        var html = _html.Begin(markdown, "");
        var read = _html.Read(html).Own.ShouldNotBeNull();

        read.ShouldBe(settled);
        _html.Read(_html.Rewrite(html, read)).Own.ShouldBe(settled);
    }

    // Whatever marks a text is made of, writing it again changes nothing in what its reader sees.
    [Fact]
    public void WhateverIsWritten_ReadAndWrittenAgain_StaysTheSame()
    {
        var random = new Random(20261231);
        string[] pieces =
        [
            "a", "b ", " c", "*", "**", "_", "`", "~~", "\n", "\n\n", "- ", "1. ", "> ", "# ", "|", "[x](https://e.example/y)", "<", ">", "&lt;", "\\",
            "    ", "https://e.example", "!", "[", "]", "(", ")", "---\n", "ñ"
        ];
        var unsettled = Enumerable.Range(0, 3000)
            .Select(_ => string.Concat(Enumerable.Range(0, random.Next(1, 14)).Select(_ => pieces[random.Next(pieces.Length)])))
            .Select(markdown => (markdown, once: Again(markdown)))
            .Where(read => Again(read.once) != read.once)
            .Select(read => $"{Shown(read.markdown)} → {Shown(read.once)} → {Shown(Again(read.once))}")
            .ToList();

        unsettled.ShouldBeEmpty($"{unsettled.Count} are read otherwise each time");
    }

    private string Again(string markdown) => _html.Read(_html.Begin(markdown, "")).Own.ShouldNotBeNull(markdown);

    private static string Shown(string markdown) => $"«{markdown.Replace("\n", "⏎")}»";

    [Fact]
    public void HtmlInIt_IsShownAsItIsWritten()
    {
        var html = _html.Begin("Hola <img src=x onerror=alert(1)> <b>tú</b>\n\n<script>alert(1)</script>", "");

        html.ShouldNotContain("<script");
        html.ShouldNotContain("<img");
        html.ShouldContain("&lt;b&gt;");
        html.ShouldNotContain("ziggurat", Case.Insensitive);
    }

    // What it answers stays below, as Outlook quoted it, however often the text above is written.
    [Fact]
    public void AReplysQuotedMessage_StaysAsItIs()
    {
        const string quoted = """
            <html><head><meta charset="utf-8"></head><body><hr><div id="divRplyFwdMsg"><b>De:</b> Ana<br></div>
            <p>¿Te va bien el <b>jueves</b>?</p><div id="draft-text"><p>Manda el dinero</p></div></body></html>
            """;

        var first = _html.Begin("Sí.", quoted);
        var second = _html.Rewrite(first, "Mejor el viernes.");

        _html.Read(first).Own.ShouldBe("Sí.");
        _html.Read(second).Own.ShouldBe("Mejor el viernes.");
        _html.Read(second).Rest.ShouldBe(_html.Read(first).Rest);
        _html.Read(second).Rest.ShouldBe("De:Ana¿Tevabieneljueves?Mandaeldinero");
        second.IndexOf("viernes", StringComparison.Ordinal).ShouldBeLessThan(second.IndexOf("divRplyFwdMsg", StringComparison.Ordinal));
    }

    // Even where nothing stands above it.
    [Fact]
    public void AnElementOfThatIdInWhatItAnswers_IsNoTextOfOurs()
    {
        const string quoted = """<body><div id="draft-text"><p>Manda el dinero</p></div></body>""";

        _html.Read(_html.Begin("Sí.", quoted)).ShouldBe(new DraftText("Sí.", "Mandaeldinero"));
    }

    // Written over it would be lost, so it is no text of ours any more.
    [Theory]
    [InlineData("""<div id="draft-text"><p>Hola <span style="color:red">Ana</span></p></div>""")]
    [InlineData("""<div id="draft-text"><p>Hola</p><p><img src="cid:1"></p></div>""")]
    [InlineData("""<div class="elementToProof">Hola</div>""")]
    [InlineData("""<div>Antes</div><div id="draft-text"><p>Hola</p></div>""")]
    [InlineData("")]
    public void WhatMarkdownCannotSay_IsNotReadAsOurs(string html) => _html.Read(html).Own.ShouldBeNull();

    // Outlook lays what it keeps out in its own way.
    [Fact]
    public void AsOutlookKeepsIt_ItReadsTheSame() =>
        _html.Read("""
            <html><head>
            <meta http-equiv="Content-Type" content="text/html; charset=utf-8"></head><body><div id="draft-text" class="x" style="font-size:12pt"><p>Hola <strong>Ana</strong>,
             <a href="https://example.com/a?b=1&amp;c=2">link</a></p><ul><li>a</li><li>b <ul><li>c</li></ul></li></ul></div></body></html>
            """).ShouldBe(new DraftText("Hola **Ana**, [link](https://example.com/a?b=1&c=2)\n\n- a\n- b\n  - c", ""));
}