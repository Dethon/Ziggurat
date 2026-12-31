using System.Text;
using Domain.DTOs.Mail;
using Domain.Tools.Mail;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Mail;

public class MailNamesTests
{
    private static readonly TimeZoneInfo _madrid = TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid");

    [Theory]
    [InlineData(1, "~k1")]
    [InlineData(36, "~k10")]
    [InlineData(200_000, "~k4abk")]
    [InlineData(int.MaxValue, "~kzik0zj")]
    public void AKey_IsReadBackAsItsNumber(int number, string key)
    {
        MailNames.KeyOf(number).ShouldBe(key);
        MailNames.NumberIn(key).ShouldBe(number);
        MailNames.NumberIn(key.ToUpperInvariant()).ShouldBe(number);
        MailNames.NumberIn($"whatever stands before it {key}").ShouldBe(number);
    }

    [Theory]
    [InlineData("Inbox")]
    [InlineData("~k")]
    [InlineData("~k0")]
    [InlineData("backup~k1")]
    [InlineData("~k1 and more")]
    [InlineData("~kzzzzzz")]
    [InlineData("~k1234567")]
    public void WhatEndsInNoKey_NamesNoMessage(string segment) => MailNames.NumberIn(segment).ShouldBeNull();

    [Fact]
    public void AMessage_IsToldByItsDateOnTheHomesClock_WhoAndSubject()
    {
        var message = Message("Tu factura de diciembre");

        MailNames.MessageSegment(message, _madrid).ShouldBe("2026-12-31T0030 Iberdrola - Tu factura de diciembre ~k7");
        MailNames.MessageSegment(message with { FromName = "" }, _madrid)
            .ShouldBe("2026-12-31T0030 facturas@iberdrola.example - Tu factura de diciembre ~k7");
        MailNames.MessageSegment(message with { To = "Bruno <bruno@example.org>" }, _madrid, sent: true)
            .ShouldBe("2026-12-31T0030 To Bruno <bruno@example.org> - Tu factura de diciembre ~k7");
        MailNames.MessageSegment(message with { FromName = "", FromAddress = "", Subject = "" }, _madrid)
            .ShouldBe("2026-12-31T0030 ~k7");
    }

    // A subject is anybody's to write: it cannot reach out of its segment, pass for another message's key, or turn the
    // rest of the name round.
    [Theory]
    [InlineData("../../etc/passwd", ".. .. etc passwd")]
    [InlineData("a/b\\c*d?e{f}g", "a b c d e f g")]
    [InlineData("pay ~k1", "pay k1")]
    [InlineData("line\r\nbreak\ttab\u0000nul\u2028sep", "line break tab nul sep")]
    [InlineData("invoice\u202Efdp.exe\u200B", "invoicefdp.exe")]
    public void ASubject_StaysInsideItsSegment(string subject, string shown)
    {
        var segment = MailNames.MessageSegment(Message(subject), _madrid);

        segment.ShouldBe($"2026-12-31T0030 Iberdrola - {shown} ~k7");
        MailNames.NumberIn(segment).ShouldBe(7);
    }

    // What a directory entry holds is counted in bytes, and a character is never cut in two.
    [Theory]
    [InlineData("a")]
    [InlineData("ñ")]
    [InlineData("🎉")]
    public void AnEndlessNameAndSubject_FitADirectoryEntry(string character)
    {
        var endless = string.Concat(Enumerable.Repeat(character, 5_000));
        var segment = MailNames.MessageSegment(
            Message(endless) with { Number = int.MaxValue, FromName = endless, To = endless }, _madrid, sent: true);

        Encoding.UTF8.GetByteCount(segment).ShouldBeLessThanOrEqualTo(255);
        segment.ShouldNotContain('\uFFFD');
        segment.ShouldEndWith("… ~kzik0zj");
    }

    [Theory]
    [InlineData("Facturas 2026", "Facturas 2026")]
    [InlineData("I/O", "I%2FO")]
    [InlineData("100%", "100%")]
    [InlineData("I%2FO", "I%252FO")]
    [InlineData("what? {a*}", "what%3F %7Ba%2A%7D")]
    [InlineData("..", "%2E%2E")]
    [InlineData("", "%20")]
    [InlineData("2026-12-31T0030 Iberdrola - Tu factura ~k7", "2026-12-31T0030 Iberdrola - Tu factura %7Ek7")]
    public void AFolder_IsItsName_EncodedWhereAPathWouldReadSomethingElse(string name, string segment)
    {
        MailNames.FolderSegment(name).ShouldBe(segment);
        MailNames.NumberIn(segment).ShouldBeNull();
    }

    private static IndexedMessage Message(string subject) => new()
    {
        Number = 7, ProviderId = "m-7", FolderId = 1, ThreadId = "", ReceivedAt = new DateTimeOffset(2026, 12, 30, 23, 30, 0, TimeSpan.Zero),
        FromName = "Iberdrola", FromAddress = "facturas@iberdrola.example", To = "", Cc = "", Subject = subject, IsRead = false,
        IsFlagged = false, IsDraft = false, HasAttachments = false, Importance = MailImportance.Normal, Categories = "", Preview = ""
    };
}