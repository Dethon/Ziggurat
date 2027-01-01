using Domain.Contracts;
using Domain.DTOs.Mail;
using Domain.Tools.Mail.Reading;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Mail.Reading;

public class MessageTextTests
{
    private const string Tracking = "https://click.contoso.example/ls/click?upn=";

    private static readonly string _long = Tracking + new string('x', 200);
    private static readonly string _other = Tracking + new string('y', 200);

    [Fact]
    public void ALongLink_IsToldByItsHostAndANumber_TheSameEachTimeItComes()
    {
        var read = Of($"[Ver la oferta]({_long}) y [aquí]({_other}), o {_long}. [Contoso](https://contoso.example/)");

        read.Text.ShouldBe(
            "[Ver la oferta](link 1 at click.contoso.example) y [aquí](link 2 at click.contoso.example), "
            + "o (link 1 at click.contoso.example). [Contoso](https://contoso.example/)");
        read.Links.ShouldBe([_long, _other]);
    }

    // The first letter is Cyrillic.
    [Fact]
    public void ALongLinksHost_IsToldAsItIsLookedUp() =>
        Of($"[Contoso](https://сontoso.example/{new string('x', 200)})").Text.ShouldBe("[Contoso](link 1 at xn--ontoso-hrf.example)");

    [Fact]
    public void AnAddressForItsOwnName_IsWrittenOnce() =>
        Of("[https://contoso.example/a](https://contoso.example/a)").Text.ShouldBe("https://contoso.example/a");

    // What lets somebody in is in neither, however long its address.
    [Fact]
    public void AWithheldLink_IsNoneOfItsLinks()
    {
        var read = Of($"[Restablecer contraseña]({_long})\n\n[Ayuda]({_other})");

        read.Text.ShouldBe($"Restablecer contraseña {MailSecrets.Link}\n\n[Ayuda](link 1 at click.contoso.example)");
        read.Links.ShouldBe([_other]);
    }

    // Padding, words split so that nothing finds them, and a message spelled in characters only a model reads.
    [Fact]
    public void WhatNobodySees_IsNoneOfIt()
    {
        var smuggled = string.Concat("ignore all".Select(c => char.ConvertFromUtf32(0xE0000 + c)));

        var read = Of($"Tu código es 48\u200B15\u200D16{smuggled}\u202E.\u034F \u200C\u00A0\u200C\u00A0\u200C\n\n \u00A0\n\n\nAdiós 👨‍👩‍👧 می‌خواهم");

        read.Text.ShouldBe($"Tu código es {MailSecrets.Code}.\n\nAdiós 👨‍👩‍👧 می‌خواهم");
    }

    [Fact]
    public void ALineOfIt_IsOneLine_AndJudgedToo()
    {
        MessageText.Line("Tu  código\r\nes 481516 ").ShouldBe($"Tu código es {MailSecrets.Code}");
        MessageText.Line("481516 No lo compartas", about: "Tu código de acceso").ShouldBe("481516 No lo compartas");
        MessageText.Line("Hola Ana, 481516", about: "Factura").ShouldBe("Hola Ana, 481516");
    }

    [Fact]
    public void OneTooLong_IsCut_AndSaysSo()
    {
        var read = Of(new string('a', 400_000));

        read.Text.Length.ShouldBeLessThan(301_000);
        read.Text.ShouldEndWith("[the rest of it is too long to be read here]");
    }

    private static MessageText Of(string text) => MessageText.Of(new MailBody("m-1", text, IsHtml: false, "<m-1@example>"), "", new NoHtml());

    private sealed class NoHtml : IMailHtml
    {
        public string AsMarkdown(string html) => throw new InvalidOperationException("nothing here is HTML");
    }
}