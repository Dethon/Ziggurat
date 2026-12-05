using System.Globalization;
using Domain.Contracts;
using Infrastructure.Clients.Video;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Clients.Documents;

// A PDF the model reads, counted by qpdf in the agent's own container before it is sent as it is: most
// PDFs keep their pages in compressed object streams, so only a tool that reads the structure can say
// how many there are. qpdf opens the file and nothing it names — no network, no other file — and runs
// behind the gate every read shares, with its time budget.
public sealed class QpdfDocumentReader(
    DocumentReadSettings settings, ReadGate reads, ILogger<QpdfDocumentReader> logger, string qpdf = "qpdf")
    : IDocumentReader
{
    // qpdf's exit codes: 0 read cleanly, 3 read with warnings it recovered from (a damaged xref table is
    // common and rebuilt); 2 could not read it.
    private const int Warnings = 3;

    public long MaxSourceBytes => settings.MaxSourceBytes;

    public Task<DocumentReading> ReadAsync(ReadOnlyMemory<byte> pdf, CancellationToken ct) =>
        reads.RunAsync("PDF", settings.TimeoutSeconds, Once(pdf),
            (original, _, budget) => CountAsync(original, budget),
            reason => new DocumentReading.Refused(reason), logger, ct);

    private async Task<DocumentReading> CountAsync(string original, CancellationToken ct)
    {
        var run = await ToolProcess.RunAsync(qpdf, ["--show-npages", original], ct);
        if (run.ExitCode is not (0 or Warnings)
            || !int.TryParse(run.Output.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pages))
        {
            return new DocumentReading.Refused(run.Error.Contains("password", StringComparison.OrdinalIgnoreCase)
                ? "The PDF is protected by a password, so it cannot be read. Tell the person."
                : "The file could not be read as a PDF.");
        }

        return pages > settings.MaxPages
            ? new DocumentReading.Refused(
                $"The PDF has {pages} pages, over this host's limit of {settings.MaxPages} for reading one. "
                + "Tell the person it is too long to read whole; its text can be pulled out in the sandbox.",
                pages)
            : new DocumentReading.Counted(pages);
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Once(ReadOnlyMemory<byte> pdf)
    {
        await Task.CompletedTask;
        yield return pdf;
    }
}