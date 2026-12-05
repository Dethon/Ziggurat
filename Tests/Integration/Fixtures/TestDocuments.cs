using System.Diagnostics;
using System.Text;

namespace Tests.Integration.Fixtures;

// PDFs made the way a test needs them: a plain one written here byte by byte, one line of text a page,
// and the shapes only a PDF tool writes — pages packed in compressed object streams, as most PDFs a
// person has are, and a password-protected copy — made from it by the qpdf on this machine, the tool the
// agent counts pages with. Where qpdf is not installed `Missing` says so, and a test skips with that
// reason.
public static class TestDocuments
{
    private static readonly Lazy<string?> _qpdf = new(() =>
    {
        try
        {
            using var probe = Process.Start(new ProcessStartInfo("qpdf", "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
            probe.StandardOutput.ReadToEnd();
            probe.WaitForExit();
            return probe.ExitCode == 0 ? null : "qpdf --version failed on this machine";
        }
        catch (Exception e)
        {
            return $"qpdf is not installed on this machine ({e.Message}); the agent counts a PDF's pages with it";
        }
    });

    public static string? Missing => _qpdf.Value;

    // One line a page, so a model asked about a page can be checked against what it says.
    public static byte[] Pdf(params string[] pages)
    {
        var fontId = 3 + 2 * pages.Length;
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Kids [{string.Join(' ', pages.Select((_, i) => $"{3 + 2 * i} 0 R"))}] /Count {pages.Length} >>"
        };
        foreach (var (text, index) in pages.Select((text, index) => (text, index)))
        {
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 {fontId} 0 R >> >> /Contents {4 + 2 * index} 0 R >>");
            var stream = $"BT /F1 18 Tf 72 700 Td ({text}) Tj ET";
            objects.Add($"<< /Length {stream.Length} >>\nstream\n{stream}\nendstream");
        }

        objects.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");

        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        foreach (var (body, index) in objects.Select((body, index) => (body, index)))
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{index + 1} 0 obj\n{body}\nendobj\n");
        }

        var xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        offsets.ForEach(offset => pdf.Append($"{offset:D10} 00000 n \n"));
        pdf.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    public static string[] Pages(int count) =>
        Enumerable.Range(1, count).Select(page => $"This is page {page}.").ToArray();

    // Every object a PDF tool can pack, packed into compressed object streams: a page is then nowhere
    // in the file's bytes as text.
    public static Task<byte[]> Packed(byte[] pdf) =>
        QpdfAsync(pdf, "--object-streams=generate", "--compress-streams=y");

    public static Task<byte[]> PasswordProtected(byte[] pdf) =>
        QpdfAsync(pdf, "--encrypt", "open-sesame", "owner-secret", "256", "--");

    private static async Task<byte[]> QpdfAsync(byte[] pdf, params string[] arguments)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"test-documents-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var input = Path.Combine(directory, "in.pdf");
            var output = Path.Combine(directory, "out.pdf");
            await File.WriteAllBytesAsync(input, pdf);
            var start = new ProcessStartInfo("qpdf") { RedirectStandardOutput = true, RedirectStandardError = true };
            new[] { input }.Concat(arguments).Append(output).ToList().ForEach(start.ArgumentList.Add);
            using var process = Process.Start(start)!;
            var error = process.StandardError.ReadToEndAsync();
            await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            return process.ExitCode == 0
                ? await File.ReadAllBytesAsync(output)
                : throw new InvalidOperationException($"qpdf could not make the test PDF: {await error}");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}