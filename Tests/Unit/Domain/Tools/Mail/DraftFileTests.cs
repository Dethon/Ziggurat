using Domain.DTOs.FileSystem;
using Domain.DTOs.Mail;
using Domain.Tools.Mail.Drafting;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Mail;

public class DraftFileTests
{
    private static DraftFile Parsed(string content)
    {
        DraftFile.Parse(content).TryGetValue(out var file, out var error).ShouldBeTrue(error?.Message);
        return file!;
    }

    [Fact]
    public void WhatIsWritten_IsReadAsItWas()
    {
        var file = new DraftFile
        {
            To = [new MailAddress("García, Ana", "ana@example.com"), new MailAddress("", "luis@example.com")],
            Cc = [new MailAddress("Eva", "eva@example.com")],
            Bcc = [],
            Subject = "Re: \"el jueves\": sí",
            Answers = 123_456,
            Text = "Hola:\n\n---\n\nto: nadie"
        };

        file.Write().ShouldBe("""
            ---
            to: "García, Ana" <ana@example.com>, luis@example.com
            cc: Eva <eva@example.com>
            subject: Re: "el jueves": sí
            reply_to: ~k2n9c
            ---

            Hola:

            ---

            to: nadie

            """);
        var read = Parsed(file.Write());
        read.To.ShouldBe(file.To);
        read.Cc.ShouldBe(file.Cc);
        // Left out, since nobody is.
        read.Bcc.ShouldBeNull();
        (read.Subject, read.Answers, read.ToAll, read.Text).ShouldBe((file.Subject, file.Answers, false, file.Text));
        Parsed((file with { Subject = "\"todo\"" }).Write()).Subject.ShouldBe("\"todo\"");
    }

    [Theory]
    [InlineData("to: ana@example.com; Luis <luis@example.com>")]
    [InlineData("to: [ana@example.com, \"Luis <luis@example.com>\"]")]
    [InlineData("to:\n  - ana@example.com\n  - Luis <luis@example.com>")]
    [InlineData("To: ana@example.com, Luis <luis@example.com>, ANA@example.com")]
    public void People_AreReadHoweverTheyAreListed(string header) =>
        Parsed($"---\n{header}\n---\n").To.ShouldBe([new MailAddress("", "ana@example.com"), new MailAddress("Luis", "luis@example.com")]);

    // Left out is as whoever keeps the mailbox would have it, and empty is nobody.
    [Fact]
    public void AHeaderLeftOut_IsNotAnEmptyOne()
    {
        var file = Parsed("---\ncc:\nreply_to_all: /mail/outlook/folders/Inbox/2026-12-31T0914 Ana - Hola ~k2n9c/\n---\nSí.");

        file.To.ShouldBeNull();
        file.Cc.ShouldBe([]);
        file.Subject.ShouldBeNull();
        (file.Answers, file.ToAll, file.Text).ShouldBe((123_456, true, "Sí."));
    }

    [Theory]
    [InlineData("to: Ana García", "'Ana García' in to is no address")]
    [InlineData("to: luis@example.com, ana@localhost", "'ana@localhost' in to is no address")]
    [InlineData("cc: ana@@example.com", "'ana@@example.com' in cc is no address")]
    [InlineData("bcc: ana garcia@example.com", "'ana garcia@example.com' in bcc is no address")]
    [InlineData("to: ana@exa mple.com", "in to is no address")]
    [InlineData("reply_to: the last one", "'the last one' names no message")]
    [InlineData("reply_to: ~k1\nreply_to_all: ~k1", "answers one message")]
    [InlineData("attachments: a.pdf", "no 'attachments'")]
    [InlineData("hola", "'hola' is no header")]
    public void WhatIsWrong_IsNamed(string headers, string says)
    {
        DraftFile.Parse($"---\n{headers}\n---\nHola").TryGetValue(out _, out var error).ShouldBeFalse();
        error!.Message.ShouldContain(says);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Hola Ana")]
    [InlineData("---\nto: ana@example.com\n\nHola")]
    public void WithoutItsHeaders_ItIsRefused_WithAnExample(string content)
    {
        DraftFile.Parse(content).TryGetValue(out _, out var error).ShouldBeFalse();
        error!.Hint!.ShouldContain(DraftFile.Example);
        Parsed(DraftFile.Example).Text.ShouldBe("Hi Ana,\n\nThursday works.");
    }
}