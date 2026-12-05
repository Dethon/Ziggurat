using System.Text;
using Domain.Contracts;
using Infrastructure.Clients.Documents;
using Infrastructure.Clients.Video;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Documents;

// A PDF the model reads is sent as it is; what real qpdf answers first is how many pages it has, which
// is what bounds it. Counted even where no page is in the file's bytes as text, and a file that is no
// PDF, a locked one, or one over the ceiling is said rather than thrown.
public class QpdfDocumentReaderTests
{
    private static QpdfDocumentReader Reader(int maxPages = 100) => new(
        new DocumentReadSettings { MaxPages = maxPages }, new ReadGate(2), NullLogger<QpdfDocumentReader>.Instance);

    [SkippableFact]
    public async Task APlainPdf_IsCounted()
    {
        Skip.If(TestDocuments.Missing is not null, TestDocuments.Missing);

        var read = await Reader().ReadAsync(TestDocuments.Pdf(TestDocuments.Pages(2)), default);

        read.ShouldBe(new DocumentReading.Counted(2));
    }

    // What most PDFs a person has look like: no page object anywhere in the bytes as text, so only a
    // tool that reads the file's structure counts them.
    [SkippableFact]
    public async Task PagesPackedInCompressedStreams_AreCounted()
    {
        Skip.If(TestDocuments.Missing is not null, TestDocuments.Missing);
        var packed = await TestDocuments.Packed(TestDocuments.Pdf(TestDocuments.Pages(3)));
        Encoding.Latin1.GetString(packed).ShouldNotContain("/Type /Page ");

        var read = await Reader().ReadAsync(packed, default);

        read.ShouldBe(new DocumentReading.Counted(3));
    }

    [SkippableFact]
    public async Task APdfOverThePageCeiling_IsRefusedNamingItsPages()
    {
        Skip.If(TestDocuments.Missing is not null, TestDocuments.Missing);

        var refused = (await Reader(maxPages: 2).ReadAsync(TestDocuments.Pdf(TestDocuments.Pages(3)), default))
            .ShouldBeOfType<DocumentReading.Refused>();

        refused.Pages.ShouldBe(3);
        refused.Reason.ShouldContain("3 pages");
        refused.Reason.ShouldContain("2");
    }

    [SkippableFact]
    public async Task AFileThatIsNoPdf_IsRefused()
    {
        Skip.If(TestDocuments.Missing is not null, TestDocuments.Missing);

        var refused = (await Reader().ReadAsync("%PDF-1.4 and then nothing a PDF holds"u8.ToArray(), default))
            .ShouldBeOfType<DocumentReading.Refused>();

        refused.Reason.ShouldContain("could not be read as a PDF");
    }

    // No model opens it either, so it is said before it is sent.
    [SkippableFact]
    public async Task APasswordProtectedPdf_IsRefusedSayingSo()
    {
        Skip.If(TestDocuments.Missing is not null, TestDocuments.Missing);
        var locked = await TestDocuments.PasswordProtected(TestDocuments.Pdf(TestDocuments.Pages(1)));

        var refused = (await Reader().ReadAsync(locked, default)).ShouldBeOfType<DocumentReading.Refused>();

        refused.Reason.ShouldContain("password");
    }
}