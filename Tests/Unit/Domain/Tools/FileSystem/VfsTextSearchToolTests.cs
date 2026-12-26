using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.FileSystem;
using Microsoft.Extensions.AI;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Tools.FileSystem;

public class VfsTextSearchToolTests
{
    private readonly Mock<IVirtualFileSystemRegistry> _registry = new();
    private readonly Mock<IFileSystemBackend> _backend = new();
    private readonly VfsTextSearchTool _tool;

    public VfsTextSearchToolTests()
    {
        _tool = new VfsTextSearchTool(_registry.Object);
    }

    // One path, a file's or a directory's, which the tool tells apart: a mount takes the two apart, and asked with
    // an argument for each a model named neither in 12 of 147 searches (2026-12-23).
    [Fact]
    public void ThePath_IsTheOnePlaceASearchNames_AndRequired()
    {
        var schema = AIFunctionFactory.Create(_tool.RunAsync).JsonSchema;

        schema.GetProperty("required").EnumerateArray().Select(name => name.GetString()).ShouldBe(["query", "path"], ignoreOrder: true);
        schema.GetProperty("properties").EnumerateObject().Select(property => property.Name)
            .ShouldBe(["query", "path", "regex", "filePattern", "maxResults", "contextLines", "outputMode"], ignoreOrder: true);
    }

    // A directory scopes a subtree: the backend gets it as `directoryPath` and no path.
    [Fact]
    public async Task RunAsync_DirectoryPath_SearchesThatSubtree()
    {
        _registry.Setup(r => r.Resolve("/vault/notes"))
            .Returns(Resolved(_backend.Object, "notes"));
        IsThere("notes", directory: true);
        _backend.Setup(b => b.SearchAsync("api", true, null, "notes", "*.md", 10, 0,
                VfsTextSearchOutputMode.FilesOnly, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Found("notes/api.md"));

        var result = await _tool.RunAsync("api", "/vault/notes", regex: true,
            filePattern: "*.md", maxResults: 10, contextLines: 0,
            outputMode: VfsTextSearchOutputMode.FilesOnly);

        result!["filesWithMatches"]!.GetValue<int>().ShouldBe(1);
        _backend.Verify(b => b.SearchAsync("api", true, null, "notes", "*.md", 10, 0,
            VfsTextSearchOutputMode.FilesOnly, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RunAsync_APartThatDidNotAnswer_IsSaidToBeUnread()
    {
        _registry.Setup(r => r.Resolve("/watches")).Returns(Resolved(_backend.Object, ""));
        _backend.Setup(b => b.SearchAsync("api", false, null, "", null, 50, 1,
                VfsTextSearchOutputMode.Content, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Found("porch/watch.json").Map(found => found with { Unavailable = ["sugary-watches"] }));

        var result = await _tool.RunAsync("api", "/watches");

        result["hint"]!.GetValue<string>().ShouldStartWith("sugary-watches did not answer");
    }

    // What a mount cannot say is searched as the directory it most often is, and the mount's own answer stands: one
    // with no file_info, a path that is not there, a mount's root, which is asked nothing.
    [Theory]
    [InlineData("missing", "notes")]
    [InlineData("unsupported", "notes")]
    [InlineData("root", "")]
    public async Task RunAsync_APathNotKnownToBeAFile_IsSearchedAsADirectory(string said, string relative)
    {
        _registry.Setup(r => r.Resolve("/vault/notes")).Returns(Resolved(_backend.Object, relative));
        _backend.Setup(b => b.InfoAsync("notes", It.IsAny<CancellationToken>())).ReturnsAsync(said == "missing"
            ? new FsResult<FsInfoResult>.Ok(new FsInfoResult { Exists = false, Path = "notes" })
            : FsError.Fail<FsInfoResult>(ToolError.Codes.UnsupportedOperation, "No file_info here."));
        _backend.Setup(b => b.SearchAsync("api", false, null, relative, null, 50, 1,
                VfsTextSearchOutputMode.Content, It.IsAny<CancellationToken>()))
            .ReturnsAsync(FsError.Fail<FsSearchResult>(ToolError.Codes.NotFound, "Path not found: notes"));

        var result = await _tool.RunAsync("api", "/vault/notes");

        result["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.NotFound);
        _backend.Verify(b => b.InfoAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), said == "root" ? Times.Never : Times.Once);
    }

    // The single-file scope, and a backend whose paths carry a leading slash (the non-disk mounts).
    [Fact]
    public async Task RunAsync_SingleFileScope_ReportsTheCallersVirtualPath()
    {
        _registry.Setup(r => r.Resolve("/ha/light/kitchen/state.json"))
            .Returns(Resolved(_backend.Object, "light/kitchen/state.json", "/ha"));
        IsThere("light/kitchen/state.json", directory: false);
        _backend.Setup(b => b.SearchAsync("on", false, "light/kitchen/state.json", null, null, 50, 1,
                VfsTextSearchOutputMode.Content, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Found("/light/kitchen/state.json"));

        var result = await _tool.RunAsync("on", "/ha/light/kitchen/state.json");

        result!["path"]!.GetValue<string>().ShouldBe("/ha/light/kitchen/state.json");
        result["results"]![0]!["file"]!.GetValue<string>().ShouldBe("/ha/light/kitchen/state.json");
    }

    // Same bargain as the glob: the budget is explained by the result that hit it, not by the
    // description every request pays for. The search has two budgets and the hint names which
    // ended the walk, because "0 files searched" against a large scan is a filePattern that
    // excluded everything, and only the hint can say so.
    [Fact]
    public async Task RunAsync_BudgetReached_SaysSoInTheResult_AndHowToNarrow()
    {
        _registry.Setup(r => r.Resolve("/sandbox"))
            .Returns(Resolved(_backend.Object, "", "/sandbox"));
        _backend.Setup(b => b.SearchAsync("needle", false, null, "", "*.xyz", 50, 1,
                VfsTextSearchOutputMode.Content, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FsResult<FsSearchResult>.Ok(new FsSearchResult
            {
                Query = "needle",
                Regex = false,
                Path = "",
                FilesSearched = 0,
                FilesWithMatches = 0,
                TotalMatches = 0,
                Truncated = false,
                EntriesScanned = 50_000,
                BudgetReached = true,
                Results = []
            }));

        var result = await _tool.RunAsync("needle", "/sandbox", filePattern: "*.xyz");

        var hint = result!["hint"]!.GetValue<string>();
        hint.ShouldContain("50,000");
        hint.ShouldContain("filePattern");
        hint.ShouldContain("path");
    }

    [Fact]
    public async Task RunAsync_WalkEnded_CarriesNoHint()
    {
        _registry.Setup(r => r.Resolve("/vault/notes"))
            .Returns(Resolved(_backend.Object, "notes"));
        IsThere("notes", directory: true);
        _backend.Setup(b => b.SearchAsync("api", false, null, "notes", null, 50, 1,
                VfsTextSearchOutputMode.Content, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Found("notes/api.md"));

        var result = await _tool.RunAsync("api", "/vault/notes");

        result!["hint"].ShouldBeNull();
    }

    private void IsThere(string path, bool directory) =>
        _backend.Setup(b => b.InfoAsync(path, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FsResult<FsInfoResult>.Ok(new FsInfoResult { Exists = true, Path = path, IsDirectory = directory }));

    private static FsResult<FsSearchResult> Found(string file) =>
        new FsResult<FsSearchResult>.Ok(new FsSearchResult
        {
            Query = "q",
            Regex = false,
            Path = file,
            FilesSearched = 1,
            FilesWithMatches = 1,
            TotalMatches = 1,
            Truncated = false,
            Results = [new FsSearchFileResult { File = file, MatchCount = 1 }]
        });

    private static FsResult<FileSystemResolution> Resolved(
        IFileSystemBackend backend, string relativePath, string mountPoint = "") =>
        new FsResult<FileSystemResolution>.Ok(new FileSystemResolution(backend, relativePath, mountPoint));
}