using System.Text.Json.Nodes;
using Domain.DTOs;
using Domain.Tools;
using Domain.Tools.Text;
using Shouldly;

namespace Tests.Unit.Domain.Text;

public class TextSearchToolTests : IDisposable
{
    private readonly string _testDir;
    private readonly TestableTextSearchTool _tool;

    public TextSearchToolTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"text-search-tests-{Guid.NewGuid()}");
        Directory.CreateDirectory(_testDir);
        _tool = new TestableTextSearchTool(_testDir, [".md", ".txt"]);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDir))
        {
            Directory.Delete(_testDir, true);
        }
    }

    [Fact]
    public void Run_FindsMatchesAcrossMultipleFiles()
    {
        CreateTestFile("doc1.md", "# About Kubernetes\nKubernetes is great");
        CreateTestFile("doc2.md", "# Setup\nNo match here");
        CreateTestFile("doc3.md", "# Config\nConfigure kubernetes cluster");

        var result = _tool.TestRun("kubernetes");

        result["filesWithMatches"]!.GetValue<int>().ShouldBe(2);
        result["totalMatches"]!.GetValue<int>().ShouldBe(3);
    }

    [Fact]
    public void Run_IncludesNearestHeading()
    {
        CreateTestFile("doc.md", "# Introduction\nSome text\n## Setup\nFind this target");

        var result = _tool.TestRun("target");

        var match = result["results"]!.AsArray()[0]!["matches"]!.AsArray()[0]!;
        match["section"]!.ToString().ShouldBe("Setup");
    }

    [Fact]
    public void Run_WithContextLines_IncludesContext()
    {
        CreateTestFile("doc.md", "Line 1\nLine 2\nTarget line\nLine 4\nLine 5");

        var result = _tool.TestRun("Target", contextLines: 2);

        var match = result["results"]!.AsArray()[0]!["matches"]!.AsArray()[0]!;
        var context = match["context"]!;
        context["before"]!.AsArray().Count.ShouldBe(2);
        context["after"]!.AsArray().Count.ShouldBe(2);
    }

    [Fact]
    public void Run_RespectsMaxResults()
    {
        var content = string.Join("\n", Enumerable.Range(1, 100).Select(i => $"match line {i}"));
        CreateTestFile("many.md", content);

        var result = _tool.TestRun("match", maxResults: 10);

        result["totalMatches"]!.GetValue<int>().ShouldBe(10);
        result["truncated"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public void Run_LongLines_AreCutAroundTheMatch()
    {
        var filler = new string('x', 50_000);
        CreateTestFile("generated.md", $"# {filler}\n{filler}needle{filler}");

        var match = _tool.TestRun("needle")["results"]!.AsArray()[0]!["matches"]!.AsArray()[0]!;

        match["text"]!.ToString().ShouldContain("needle");
        match.ToJsonString().Length.ShouldBeLessThan(700);
    }

    [Fact]
    public void Run_OnAMountWithNoList_SearchesEveryNameThatHoldsText()
    {
        CreateTestFile("doc.md", "Find this");
        CreateTestFile("script.ps1", "Find this too");
        CreateTestFile("Makefile", "Find: this");

        var result = new TestableTextSearchTool(_testDir, null).TestRun("Find");

        result["filesWithMatches"]!.GetValue<int>().ShouldBe(3);
    }

    // A file opened and found to be no text was still opened: it counts among the files read, which is
    // what the read budget bounds, and gives no match however its bytes read as characters.
    [Fact]
    public void Run_AFileHoldingBinary_IsPassedOver_AndCountsAsRead()
    {
        CreateTestFile("doc.md", "Find this");
        File.WriteAllBytes(Path.Combine(_testDir, "blob.dat"), [0, 1, 2, 0, .. "Find this too"u8]);

        var result = new TestableTextSearchTool(_testDir, null).TestRun("Find");

        result["filesWithMatches"]!.GetValue<int>().ShouldBe(1);
        result["results"]![0]!["file"]!.GetValue<string>().ShouldEndWith("doc.md");
        result["filesSearched"]!.GetValue<int>().ShouldBe(2);
    }

    [Fact]
    public void Run_OneFileHoldingBinary_IsRefusedAsNotText()
    {
        File.WriteAllBytes(Path.Combine(_testDir, "blob.md"), [0, 1, 2, 0, .. "Find this too"u8]);

        _tool.TestRun("Find", filePath: "blob.md")
            .ShouldBeError(ToolError.Codes.InvalidArgument)["message"]!.GetValue<string>()
            .ShouldContain("not text");
    }

    [Fact]
    public void Run_SkipsDisallowedExtensions()
    {
        CreateTestFile("doc.md", "Find this");
        CreateTestFile("script.ps1", "Find this too");

        var result = _tool.TestRun("Find");

        result["filesWithMatches"]!.GetValue<int>().ShouldBe(1);
    }

    [Fact]
    public void Run_WithFilePath_SearchesSingleFileCorrectly()
    {
        CreateTestFile("target.md", "Find this line\nAnd this one too");
        CreateTestFile("other.md", "Find this also");

        var filePath = Path.Combine(_testDir, "target.md");
        var result = _tool.TestRun("Find", filePath: filePath);

        result["filesSearched"]!.GetValue<int>().ShouldBe(1);
        result["filesWithMatches"]!.GetValue<int>().ShouldBe(1);
        result["totalMatches"]!.GetValue<int>().ShouldBe(1);

        Directory.CreateDirectory(Path.Combine(_testDir, "subdir"));
        CreateTestFile("subdir/target.md", "Find this line");

        var subFilePath = Path.Combine(_testDir, "subdir", "target.md");
        var result2 = _tool.TestRun("Find", filePath: subFilePath, filePattern: "*.txt", directoryPath: "/nonexistent");

        result2["filesSearched"]!.GetValue<int>().ShouldBe(1);
        result2["totalMatches"]!.GetValue<int>().ShouldBe(1);

        var result3 = _tool.TestRun("nonexistent", filePath: filePath);

        result3["filesWithMatches"]!.GetValue<int>().ShouldBe(0);
        result3["totalMatches"]!.GetValue<int>().ShouldBe(0);

        CreateTestFile("todos.md", "TODO: Fix bug\nFIXME: Later\nTODO: Add test");
        var todosPath = Path.Combine(_testDir, "todos.md");
        var result4 = _tool.TestRun("TODO:.*", regex: true, filePath: todosPath);

        result4["totalMatches"]!.GetValue<int>().ShouldBe(2);
    }

    [Fact]
    public void Run_OutputModes_ReturnCorrectFormat()
    {
        CreateTestFile("doc1.md", "Hello World\nHello again");
        CreateTestFile("doc2.md", "Hello there");

        var filesOnlyResult = _tool.TestRun("Hello", outputMode: VfsTextSearchOutputMode.FilesOnly);

        filesOnlyResult["filesWithMatches"]!.GetValue<int>().ShouldBe(2);
        var firstResult = filesOnlyResult["results"]!.AsArray()[0]!;
        firstResult["matchCount"]!.GetValue<int>().ShouldBeGreaterThan(0);
        firstResult.AsObject().ContainsKey("matches").ShouldBeFalse();

        var contentResult = _tool.TestRun("Hello", outputMode: VfsTextSearchOutputMode.Content);

        var contentFirstResult = contentResult["results"]!.AsArray()[0]!;
        contentFirstResult["matches"]!.AsArray().Count.ShouldBeGreaterThan(0);
    }

    // The jail vets the search root, but a symlink discovered inside the tree can point
    // anywhere — the recursive scan must not follow it, or foreign file content gets served
    // as search results (and a cycle would recurse forever).
    [Fact]
    public void Run_SymlinkedDirectoryInsideVault_IsNotSearched()
    {
        var outside = _testDir + "-outside";
        Directory.CreateDirectory(outside);
        try
        {
            File.WriteAllText(Path.Combine(outside, "leak.md"), "kubernetes secret");
            Directory.CreateSymbolicLink(Path.Combine(_testDir, "linked"), outside);
            CreateTestFile("real.md", "kubernetes real");

            var result = _tool.TestRun("kubernetes");

            result["filesWithMatches"]!.GetValue<int>().ShouldBe(1);
            result["totalMatches"]!.GetValue<int>().ShouldBe(1);
        }
        finally
        {
            Directory.Delete(outside, true);
        }
    }

    // filePattern is the caller's, and .NET resolves a leading "../" inside a search pattern, so
    // handing it to EnumerateFiles reads files above the vault root.
    [Fact]
    public void Run_FilePatternEscapingTheVault_MatchesNothingOutsideIt()
    {
        var outside = _testDir + "-outside";
        Directory.CreateDirectory(outside);
        try
        {
            File.WriteAllText(Path.Combine(outside, "secret.md"), "kubernetes secret");
            CreateTestFile("real.md", "kubernetes real");

            var result = _tool.TestRun("kubernetes", filePattern: "../*.md");

            result["results"]!.AsArray()
                .Select(r => r!["file"]!.ToString())
                .ShouldNotContain(f => f.Contains("secret"));
            result["totalMatches"]!.GetValue<int>().ShouldBe(0);
        }
        finally
        {
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public void Run_FilePatternNamingAMissingDirectory_AnswersAnEmptyResult()
    {
        CreateTestFile("real.md", "kubernetes real");

        var result = _tool.TestRun("kubernetes", filePattern: "docs/*.md");

        result["totalMatches"]!.GetValue<int>().ShouldBe(0);
        result["filesWithMatches"]!.GetValue<int>().ShouldBe(0);
    }

    [Fact]
    public void Run_FilePatternWithADirectory_MatchesTheVaultRelativePath()
    {
        CreateTestFile("docs/guide.md", "kubernetes doc");
        CreateTestFile("root.md", "kubernetes root");

        var result = _tool.TestRun("kubernetes", filePattern: "docs/*.md");

        result["filesWithMatches"]!.GetValue<int>().ShouldBe(1);
        result["results"]!.AsArray()[0]!["file"]!.ToString().ShouldBe("docs/guide.md");
    }

    [Fact]
    public void Run_BareFilePattern_StillMatchesNestedFiles()
    {
        CreateTestFile("docs/guide.md", "kubernetes doc");
        CreateTestFile("docs/notes.txt", "kubernetes notes");

        var result = _tool.TestRun("kubernetes", filePattern: "*.md");

        result["filesWithMatches"]!.GetValue<int>().ShouldBe(1);
        result["results"]!.AsArray()[0]!["file"]!.ToString().ShouldBe("docs/guide.md");
    }

    // A file pattern that excludes everything still walks the tree, and on the sandbox mount that
    // tree is the whole container. The budget is lowered rather than met: twenty files prove what
    // fifty thousand would, and cost nothing to build.
    [Fact]
    public void Run_FilePatternMatchingNothing_StopsAtTheEntriesBudgetAndSaysSo()
    {
        CreateManyFiles(20);
        var tool = new TestableTextSearchTool(_testDir, [".md"], scanBudget: 5);

        var result = tool.TestRun("kubernetes", filePattern: "*.pdf");

        result["budgetReached"]!.GetValue<bool>().ShouldBeTrue();
        result["entriesScanned"]!.GetValue<int>().ShouldBe(5);
        result["filesSearched"]!.GetValue<int>().ShouldBe(0);
    }

    [Fact]
    public void Run_ContentMatchingNothing_StopsAtTheFilesReadBudgetAndSaysSo()
    {
        CreateManyFiles(20);
        var tool = new TestableTextSearchTool(_testDir, [".md"], readBudget: 3);

        var result = tool.TestRun("nothing-here");

        result["budgetReached"]!.GetValue<bool>().ShouldBeTrue();
        result["filesSearched"]!.GetValue<int>().ShouldBe(3);
        result["truncated"]!.GetValue<bool>().ShouldBeFalse();
    }

    // A tree that happens to end on the budget was covered in full, which is a different answer
    // from a budget that cut the walk short.
    [Fact]
    public void Run_ATreeEndingExactlyOnABudget_ReportsFullCoverage()
    {
        CreateManyFiles(3);
        var tool = new TestableTextSearchTool(_testDir, [".md"], scanBudget: 3, readBudget: 3);

        var result = tool.TestRun("kubernetes");

        result["budgetReached"]!.GetValue<bool>().ShouldBeFalse();
        result["filesSearched"]!.GetValue<int>().ShouldBe(3);
        result["entriesScanned"]!.GetValue<int>().ShouldBe(3);
    }

    [Fact]
    public void Run_ASingleNamedFile_WalksNothingAndIsNeverBounded()
    {
        CreateManyFiles(20);
        var tool = new TestableTextSearchTool(_testDir, [".md"], scanBudget: 1, readBudget: 1);

        var result = tool.TestRun("kubernetes", filePath: Path.Combine(_testDir, "file01.md"));

        result["filesSearched"]!.GetValue<int>().ShouldBe(1);
        result["totalMatches"]!.GetValue<int>().ShouldBe(1);
        result["budgetReached"]!.GetValue<bool>().ShouldBeFalse();
        result["entriesScanned"]!.GetValue<int>().ShouldBe(0);
    }

    [Fact]
    public void Run_CancelledPartWayThroughTheWalk_EndsAsAnAbort()
    {
        CreateManyFiles(20);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Should.Throw<OperationCanceledException>(() => _tool.TestRun("kubernetes", cancellationToken: cts.Token));
    }

    // The single-file path walks nothing, so the walk's own between-entries check never runs — the
    // line loop is the only place a cancelled caller can be honoured, and a multi-hundred-MB file
    // is exactly where honouring it matters.
    [Fact]
    public void Run_CancelledSingleFileSearch_EndsAsAnAbortRatherThanACompletedResult()
    {
        CreateTestFile("target.md", "kubernetes here");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Should.Throw<OperationCanceledException>(() => _tool.TestRun(
            "kubernetes", filePath: Path.Combine(_testDir, "target.md"), cancellationToken: cts.Token));
    }

    // The shape the sandbox mount's alias has. Without the reparse-point skip the walk never ends,
    // and nothing else about the result would look wrong.
    [Fact]
    public void Run_ALinkPointingAtItsOwnAncestor_IsNeitherSearchedNorEntered()
    {
        CreateTestFile("real.md", "kubernetes real");
        Directory.CreateSymbolicLink(Path.Combine(_testDir, "self"), _testDir);

        var result = _tool.TestRun("kubernetes");

        result["filesWithMatches"]!.GetValue<int>().ShouldBe(1);
        result["entriesScanned"]!.GetValue<int>().ShouldBe(1);
    }

    private void CreateManyFiles(int count)
    {
        foreach (var i in Enumerable.Range(1, count))
        {
            CreateTestFile($"file{i:D2}.md", "kubernetes");
        }
    }

    private void CreateTestFile(string relativePath, string content)
    {
        var fullPath = Path.Combine(_testDir, relativePath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(fullPath, content);
    }

    private class TestableTextSearchTool(
        string vaultPath,
        string[]? allowedExtensions,
        int? scanBudget = null,
        int? readBudget = null)
        : TextSearchTool(vaultPath, allowedExtensions)
    {
        protected override int ScanBudget => scanBudget ?? base.ScanBudget;

        protected override int ReadBudget => readBudget ?? base.ReadBudget;

        public JsonNode TestRun(
            string query,
            bool regex = false,
            string? filePath = null,
            string? filePattern = null,
            string directoryPath = "/",
            int maxResults = 50,
            int contextLines = 1,
            VfsTextSearchOutputMode outputMode = VfsTextSearchOutputMode.Content,
            CancellationToken cancellationToken = default)
        {
            return Run(query, regex, filePath, filePattern, directoryPath, maxResults, contextLines,
                outputMode, cancellationToken).ToNode();
        }
    }
}