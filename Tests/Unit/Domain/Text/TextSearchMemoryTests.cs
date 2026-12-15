using System.Text.Json.Nodes;
using Domain.DTOs;
using Domain.Tools.Text;
using Shouldly;

namespace Tests.Unit.Domain.Text;

// Alone, once everything that runs in parallel is done. What this measures is the process's whole heap, which is
// the suite's: beside it, what other tests came to hold during the search counted as the search's, and a run that
// was building images passed a ceiling already raised once for that.
[CollectionDefinition(nameof(TextSearchMemoryTests), DisableParallelization = true)]
public class TextSearchMemoryCollection;

[Collection(nameof(TextSearchMemoryTests))]
public class TextSearchMemoryTests : IDisposable
{
    private readonly string _testDir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"text-search-memory-tests-{Guid.NewGuid()}")).FullName;

    public void Dispose() => Directory.Delete(_testDir, true);

    // The large log is usually the file the search was for, so it is read rather than skipped — and
    // reading it holds only what a match needs. Under a whole-file read this file costs sixty-four
    // megabytes of live strings; the ceiling below is far above what streaming needs and below that.
    // No larger than that tells the two apart: the run waits for this case alone at its end.
    [Fact]
    public async Task Run_AFileFarLargerThanMemory_ReturnsItsMatchesWithoutHoldingIt()
    {
        const int lineLength = 16 * 1024;
        const int lineCount = 2 * 1024;
        WriteHugeFile("huge.md", lineLength, lineCount, "kubernetes on the last line");

        var baseline = GC.GetTotalMemory(forceFullCollection: true);
        using var sampling = new CancellationTokenSource();
        // The peak comes back as the sampler's result rather than through a shared field, so the
        // assertion reads a value the task handed it rather than one another thread is writing.
        //
        // Every sample collects first: an uncollected reading counts garbage as well as what is held, and
        // streaming a file of this size churns far more than the ceiling. A whole-file read survives the
        // collection, which is what this is here to catch.
        var sampler = Task.Run(
            async () =>
            {
                var seen = baseline;
                while (!sampling.IsCancellationRequested)
                {
                    seen = Math.Max(seen, GC.GetTotalMemory(forceFullCollection: true));
                    await Task.Delay(25, CancellationToken.None);
                }

                return seen;
            },
            CancellationToken.None);

        var result = new SearchTool(_testDir).Search("kubernetes");

        await sampling.CancelAsync();
        var peak = await sampler;

        result["totalMatches"]!.GetValue<int>().ShouldBe(1);
        var match = result["results"]!.AsArray()[0]!["matches"]!.AsArray()[0]!;
        match["line"]!.GetValue<int>().ShouldBe(lineCount);
        match["text"]!.ToString().ShouldStartWith("kubernetes on the last line");
        match["context"]!["before"]!.AsArray().Count.ShouldBe(1);
        // Streaming holds kilobytes and a whole-file read sixty-four megabytes more.
        (peak - baseline).ShouldBeLessThan(48L * 1024 * 1024);
    }

    // Apparent size without the write cost: the body is a hole, and only the newline ending each
    // line is written. What the search reads is the full length either way.
    // Filled with a letter, not left as the holes a set length makes: zero bytes are what tell the search
    // a file holds no text, and it would pass this one over.
    private void WriteHugeFile(string name, int lineLength, int lineCount, string lastLine)
    {
        using var stream = new FileStream(Path.Combine(_testDir, name), FileMode.Create, FileAccess.Write);
        byte[] line = [.. Enumerable.Repeat((byte)'a', lineLength - 1), (byte)'\n'];
        foreach (var _ in Enumerable.Range(1, lineCount - 1))
        {
            stream.Write(line);
        }

        stream.Write(System.Text.Encoding.UTF8.GetBytes(lastLine));
    }

    private sealed class SearchTool(string vaultPath) : TextSearchTool(vaultPath, [".md"])
    {
        public JsonNode Search(string query) =>
            Run(query, false, null, null, "/", 50, 1, VfsTextSearchOutputMode.Content, CancellationToken.None).ToNode();
    }
}