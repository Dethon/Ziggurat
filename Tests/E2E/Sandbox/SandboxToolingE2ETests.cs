using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.Sandbox;

// What the image ships so a command does not install it: left to themselves agents pip-install a PDF
// reader, an OCR engine and a speech model into a venv per task, and what only apt can install they
// cannot have at all — a command is unprivileged. Held as the command's user sees it, under the minimal PATH a command gets,
// because a tool installed where only root's PATH finds it is a tool the agent installs again.
[Trait("Category", "E2E")]
[Collection(SandboxE2ECollection.Name)]
public partial class SandboxToolingE2ETests(SandboxE2EFixture fixture) : IAsyncLifetime
{
    private readonly string _work = $"tooling-{Guid.NewGuid():N}";

    private string InTheContainer => $"{SandboxE2EFixture.ContainerWorkspace}/{_work}";

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        if (!fixture.Available)
        {
            return Task.CompletedTask;
        }

        var work = Path.Combine(fixture.WorkspaceOnHost, _work);
        if (Directory.Exists(work))
        {
            Directory.Delete(work, recursive: true);
        }

        return Task.CompletedTask;
    }

    // One document through every tool that would touch it: an Office conversion writes the PDF, poppler
    // reads its text and renders its page, and the OCR reads the rendering back — in Spanish, which is
    // a language pack the image has to carry. Each step's output is the next one's input, so a tool
    // that is present but broken under the command's user reddens here too.
    [SkippableFact]
    public async Task ADocument_IsConvertedReadRenderedAndRecognised_WithNothingInstalled()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var result = await ExecAsync(client,
            $"mkdir -p {InTheContainer} && cd {InTheContainer} && printf 'Glucosa de hoy\\n' > note.txt "
            + "&& soffice --headless --convert-to pdf note.txt >/dev/null 2>&1 "
            + "&& pdftotext note.pdf - | head -1 "
            + "&& qpdf --show-npages note.pdf "
            + "&& pdftoppm -r 200 -png -singlefile note.pdf page "
            + "&& tesseract page.png - -l spa 2>/dev/null | head -1 "
            + "&& identify -format '%m\\n' page.png "
            + "&& exiftool -s3 -MIMEType note.pdf "
            + "&& gs -q -dNOPAUSE -dBATCH -sDEVICE=bbox note.pdf 2>&1 | grep -c '^%%BoundingBox'",
            cts.Token);

        Stdout(result).ShouldBe("Glucosa de hoy\n1\nGlucosa de hoy\nPNG\napplication/pdf\n1\n", result.ToString());
    }

    // The command-line tools a script reaches for, each doing a little of its work rather than naming
    // its version: a compiler that links, a search that finds, an archive that comes back whole.
    [SkippableFact]
    public async Task TheCommandLineTools_Work_WithNothingInstalled()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var result = await ExecAsync(client,
            $"mkdir -p {InTheContainer} && cd {InTheContainer} "
            + "&& printf '# Hoy\\n' | pandoc -f markdown -t html "
            + "&& sqlite3 :memory: 'select 6*7' "
            + "&& printf 'uno\\ndos\\n' > words.txt && rg -c dos words.txt "
            + "&& zip -q words.zip words.txt && 7z a -bso0 -bsp0 words.7z words.txt && 7z l -ba words.7z | wc -l "
            + "&& unzip -p words.zip words.txt | wc -l "
            + "&& printf '#include <stdio.h>\\nint main(void){puts(\"built\");return 0;}\\n' > hello.c && gcc -o hello hello.c && ./hello "
            + "&& ffmpeg -v error -f lavfi -i sine=frequency=440:duration=1 -ac 1 -ar 16000 tone.wav "
            + "&& ffprobe -v error -show_entries stream=sample_rate -of csv=p=0 tone.wav "
            + "&& uv --version | cut -d' ' -f1",
            cts.Token);

        Stdout(result).ShouldBe("<h1 id=\"hoy\">Hoy</h1>\n42\n1\n1\n2\nbuilt\n16000\nuv\n", result.ToString());
    }

    // The Python packages the image pins (McpServerSandbox/python-requirements.txt), in the system's
    // own Python as the command's user imports them: every line of that file is installed at that
    // version, so the file is the whole truth about what a command finds. The imports beside it are the
    // ones whose native half is what breaks — a wheel that installs and cannot load.
    [SkippableFact]
    public async Task ThePinnedPythonPackages_AreInstalledAtTheirPins_AndImport()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var client = await fixture.ConnectAsync(cts.Token);
        var pins = Pin().Matches(File.ReadAllText(
                Path.Combine(TestHelpers.FindSolutionRoot(), "McpServerSandbox", "python-requirements.txt")))
            .Select(m => (Name: m.Groups["name"].Value, Version: m.Groups["version"].Value)).ToList();
        pins.Count.ShouldBeGreaterThan(20);

        var result = await ExecAsync(client,
            $"mkdir -p {InTheContainer} && cd {InTheContainer} "
            + "&& ffmpeg -v error -f lavfi -i sine=frequency=440:duration=1 -ac 1 -ar 16000 tone.wav "
            + "&& python3 -c \"import importlib.metadata as m, sys\n"
            + "for name in sys.argv[1:]: print(name + '==' + m.version(name))\n"
            + "import numpy, scipy, pandas, matplotlib, PIL, cv2, fitz, pdfplumber, pypdf, pytesseract, lxml, bs4\n"
            + "import openpyxl, docx, pptx, yaml, requests, yt_dlp\n"
            + "print('imported')\n"
            + "from faster_whisper.audio import decode_audio\n"
            + "print(len(decode_audio('tone.wav')))\" " + string.Join(' ', pins.Select(p => p.Name)),
            cts.Token);

        // The recording decoded is as far as speech goes with no model, which is fetched from the
        // network on first use: faster-whisper asks only for `av>=11` and the newest av it resolved
        // to (19) imported and then refused every file, so the decode is run, not the import.
        Stdout(result).ShouldBe(string.Concat(pins.Select(p => $"{p.Name}=={p.Version}\n")) + "imported\n16000\n",
            result.ToString());
    }

    // The home is every conversation's, and LibreOffice locks the profile it keeps there: of three
    // conversions started together two ended 1 having written nothing. Each run gets a profile of
    // its own (the image's soffice), so two conversations converting at once both get their file.
    [SkippableFact]
    public async Task OfficeConversionsStartedTogether_EachWriteTheirFile()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var result = await ExecAsync(client,
            $"mkdir -p {InTheContainer} && cd {InTheContainer} "
            + "&& for i in 1 2 3; do printf 'doc\\n' > d$i.txt; done "
            + "&& for i in 1 2 3; do (soffice --headless --convert-to pdf d$i.txt >/dev/null 2>&1; echo \"$i ended $?\") & done; wait; "
            + "ls d*.pdf; ls -d ~/.config/libreoffice /tmp/soffice.* 2>/dev/null | wc -l",
            cts.Token);

        Stdout(result).Split('\n', StringSplitOptions.RemoveEmptyEntries).Order().ToList()
            .ShouldBe(["0", "1 ended 0", "2 ended 0", "3 ended 0", "d1.pdf", "d2.pdf", "d3.pdf"], result.ToString());
    }

    [GeneratedRegex(@"(?m)^(?<name>[A-Za-z0-9._-]+)==(?<version>\S+)$")]
    private static partial Regex Pin();

    private static string Stdout(JsonElement result)
    {
        result.GetProperty("exitCode").GetInt32().ShouldBe(0, result.ToString());
        return result.GetProperty("stdout").GetString()!;
    }

    private static async Task<JsonElement> ExecAsync(McpClient client, string command, CancellationToken ct)
    {
        var result = await client.CallToolAsync("fs_exec", new Dictionary<string, object?>
        {
            ["path"] = "",
            ["command"] = command,
            ["timeoutSeconds"] = 150
        }, cancellationToken: ct);

        return JsonDocument.Parse(string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text)))
            .RootElement.Clone();
    }
}