using System.Text.RegularExpressions;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.FileSystem;
using Shouldly;

namespace Tests.Unit.Domain.Contracts;

public class FileSystemBackendBaseTests
{
    private sealed class BareBackend : FileSystemBackendBase
    {
        public override string FilesystemName => "bare";

        public override string DescribeMount => "A bare mount that implements nothing.";

        public FsResult<GlobScope> Prologue(string? basePath, string pattern) =>
            GlobPrologue(basePath, pattern);

        public FsResult<Regex> Compile(string query, bool regex) =>
            CompileSearchRegex(query, regex);

        public FsResult<FsGlobResult> Listing(string pattern, IEnumerable<string> entries) =>
            Glob(pattern, () => entries.ToList());

        public Task<FsResult<FsSearchResult>> Scan(
            IEnumerable<string> nodes, FsSearchScan scan, Func<string, string?> content) =>
            SearchNodesAsync(nodes, (n, _) => ValueTask.FromResult(($"/{n}", content(n))), scan, CancellationToken.None);

        public static FsResult<FsBlobReadResult> Range(byte[] file, long offset, int length) => RangeOf(file, offset, length);
    }

    private static readonly BareBackend _bare = new();

    public static TheoryData<string, Func<FileSystemBackendBase, Task<ToolErrorResult?>>> Operations() => new()
    {
        { VfsFileReadTool.Name, async b => ErrorOf(await b.ReadAsync("/x", null, null, default)) },
        { VfsFileInfoTool.Name, async b => ErrorOf(await b.InfoAsync("/x", default)) },
        { VfsTextCreateTool.Name, async b => ErrorOf(await b.CreateAsync("/x", "c", false, true, default)) },
        { VfsTextEditTool.Name, async b => ErrorOf(await b.EditAsync("/x", [], default)) },
        { VfsGlobFilesTool.Name, async b => ErrorOf(await b.GlobAsync("/", "*", default)) },
        {
            VfsTextSearchTool.Name,
            async b => ErrorOf(await b.SearchAsync("q", false, null, null, null, 50, 1, VfsTextSearchOutputMode.Content, default))
        },
        { VfsMoveTool.Name, async b => ErrorOf(await b.MoveAsync("/a", "/b", false, true, default)) },
        { VfsRemoveTool.Name, async b => ErrorOf(await b.DeleteAsync("/x", default)) },
        { VfsExecTool.Name, async b => ErrorOf(await b.ExecAsync("/", "c", null, default)) },
        { VfsCopyTool.Name, async b => ErrorOf(await b.CopyAsync("/a", "/b", false, true, default)) },
        { VfsQueryTool.Name, async b => ErrorOf(await b.QueryAsync("/", "select 1", 10, default)) }
    };

    // A refusal that only says no sends a model looking for another wording of the same call. The
    // mount's own overrides are what it can do instead, and a mount that implements nothing says
    // that rather than offering an empty list.
    [Theory]
    [MemberData(nameof(Operations))]
    public async Task Operation_NotOverridden_ReturnsUnsupportedNamingTheOperationAndTheMount(
        string operation, Func<FileSystemBackendBase, Task<ToolErrorResult?>> call)
    {
        var error = await call(_bare);

        error.ShouldNotBeNull();
        error.ErrorCode.ShouldBe(ToolError.Codes.UnsupportedOperation);
        error.Message.ShouldContain(operation);
        error.Message.ShouldContain("bare");
        var recovery = error.Recovery.ShouldNotBeNull();
        recovery.ShouldContain("/bare");
        recovery.ShouldContain("Nothing");
    }

    // The list is the mount's own overrides, read exactly as the MCP registrar reads them, so what
    // a refusal offers and what the server advertises cannot drift apart.
    [Fact]
    public async Task Operation_NotOverridden_OffersTheOperationsTheMountDoesImplement()
    {
        var refused = ErrorOf(await new ReadOnlyBackend().ExecAsync("/", "ls", null, default));

        refused!.ErrorCode.ShouldBe(ToolError.Codes.UnsupportedOperation);
        refused.Retryable.ShouldBeFalse();
        var recovery = refused.Recovery.ShouldNotBeNull();
        recovery.ShouldContain(VfsFileReadTool.Name);
        recovery.ShouldNotContain(VfsExecTool.Name);
    }

    // A mount that implements one operation. Its capability list is read off the override, exactly
    // as the MCP registrar reads it.
    private sealed class ReadOnlyBackend : FileSystemBackendBase
    {
        public override string FilesystemName => "readonly";

        public override string DescribeMount => "A mount that only reads.";

        public override Task<FsResult<FsReadResult>> ReadAsync(
            string path, int? offset, int? limit, CancellationToken ct) =>
            Task.FromResult<FsResult<FsReadResult>>(new FsResult<FsReadResult>.Ok(new FsReadResult
            {
                FilePath = path, Content = "", TotalLines = 0, Truncated = false
            }));
    }

    // Transfer machinery, which the model never calls: the refusal names the tool the wire asked for and offers
    // no other operation.
    [Fact]
    public async Task BlobOperations_NotOverridden_ReportUnsupported()
    {
        var read = ErrorOf(await _bare.ReadBlobAsync("/x", 0, 10, default)).ShouldNotBeNull();
        var write = ErrorOf(await _bare.WriteBlobAsync("/x", "", 0, false, true, default)).ShouldNotBeNull();

        read.ErrorCode.ShouldBe(ToolError.Codes.UnsupportedOperation);
        read.Message.ShouldBe("The bare filesystem does not support 'fs_blob_read'.");
        write.ErrorCode.ShouldBe(ToolError.Codes.UnsupportedOperation);
        write.Message.ShouldBe("The bare filesystem does not support 'fs_blob_write'.");
        new[] { read, write }.ShouldAllBe(e => e.Hint == null && !e.Retryable);
    }

    [Fact]
    public void GlobPrologue_BasePath_ScopesThePattern()
    {
        var (dirsOnly, matches) = _bare.Prologue("/docs", "*.md")
            .ShouldBeOfType<FsResult<GlobScope>.Ok>().Value;

        dirsOnly.ShouldBeFalse();
        matches("docs/notes.md").ShouldBeTrue();
        matches("other/notes.md").ShouldBeFalse();
    }

    [Fact]
    public void GlobPrologue_TrailingSlash_AsksForDirectoriesOnly()
    {
        var (dirsOnly, matches) = _bare.Prologue(null, "*/")
            .ShouldBeOfType<FsResult<GlobScope>.Ok>().Value;

        dirsOnly.ShouldBeTrue();
        matches("docs").ShouldBeTrue();
    }

    // The brace-expansion cap used to escape as a raw ArgumentException; only the disk glob caught
    // it. The prologue answers the standard envelope so every mount reports the pattern as invalid.
    [Fact]
    public void GlobPrologue_TooManyBraceAlternatives_ReturnsInvalidArgument()
    {
        var group = "{a,b,c,d,e,f,g,h,i}";

        var result = _bare.Prologue(null, string.Concat(group, group, group));

        result.TryGetValue(out _, out var error).ShouldBeFalse();
        error!.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
        error.Message.ShouldContain("brace");
    }

    // The glob pattern is matched under a bounded timeout, exactly like the search pattern, and the
    // entries are produced lazily inside each backend's LINQ chain — so the timeout lands while the
    // listing is being materialized. The search path has always answered the timeout envelope; the
    // glob path used to let the raw RegexMatchTimeoutException out of the tool.
    [Fact]
    public void Glob_MatchingTimesOut_ReturnsTheTimeoutEnvelope()
    {
        var result = _bare.Listing("**/*", TimingOut());

        result.TryGetValue(out _, out var error).ShouldBeFalse();
        error!.ErrorCode.ShouldBe(ToolError.Codes.Timeout);
        error.Message.ShouldContain("**/*");
    }

    private static IEnumerable<string> TimingOut()
    {
        yield return "/a";
        throw new RegexMatchTimeoutException("candidate", "pattern", TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void CompileSearchRegex_LiteralQuery_MatchesCaseInsensitively()
    {
        var compiled = _bare.Compile("a.b", regex: false);

        compiled.TryGetValue(out var matcher, out _).ShouldBeTrue();
        matcher!.IsMatch("A.B").ShouldBeTrue();
        matcher.IsMatch("axb").ShouldBeFalse();
        matcher.MatchTimeout.ShouldBeGreaterThan(TimeSpan.Zero);
    }

    [Fact]
    public async Task SearchNodesAsync_CountsFilesAndMatches()
    {
        var result = await _bare.Scan(
            ["a", "b", "c"],
            Scan("needle"),
            n => n == "c" ? null : $"line one\nneedle in {n}\nlast");

        result.TryGetValue(out var value, out _).ShouldBeTrue();
        value!.FilesSearched.ShouldBe(2);
        value.FilesWithMatches.ShouldBe(2);
        value.TotalMatches.ShouldBe(2);
        value.Truncated.ShouldBeFalse();
        value.Results.Select(r => r.File).ShouldBe(["/a", "/b"]);
    }

    [Fact]
    public async Task SearchNodesAsync_MaxResultsReached_ReportsTruncated()
    {
        var result = await _bare.Scan(
            ["a", "b"],
            Scan("needle") with { MaxResults = 1 },
            _ => "needle\nneedle");

        result.TryGetValue(out var value, out _).ShouldBeTrue();
        value!.TotalMatches.ShouldBe(1);
        value.Truncated.ShouldBeTrue();
    }

    // A generated file is one line however large it is: 33 matches in an app's sprite data answered with
    // 1.4 million characters (prod, 2026-12-12). What is kept of a line is what surrounds the match.
    [Fact]
    public async Task SearchNodesAsync_LongLines_AreCutAroundTheMatch()
    {
        var filler = new string('x', 50_000);

        var result = await _bare.Scan(
            ["a"], Scan("needle") with { ContextLines = 1 }, _ => $"{filler}\n{filler}needle{filler}\n{filler}");

        result.TryGetValue(out var value, out _).ShouldBeTrue();
        var match = value!.Results.ShouldHaveSingleItem().Matches.ShouldNotBeNull().ShouldHaveSingleItem();
        match.Text.ShouldContain("needle");
        match.Text.Length.ShouldBeLessThan(300);
        match.Context.ShouldNotBeNull().Before.ShouldHaveSingleItem().Length.ShouldBeLessThan(200);
        match.Context.After.ShouldHaveSingleItem().Length.ShouldBeLessThan(200);
    }

    [Fact]
    public async Task SearchNodesAsync_UncompilablePattern_ReturnsInvalidArgument()
    {
        var result = await _bare.Scan(["a"], Scan("[unclosed") with { Regex = true }, _ => "text");

        result.TryGetValue(out _, out var error).ShouldBeFalse();
        error!.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
    }

    // A rendered file's ranges. The last part says it is, so a reader asks for no more; past the end is the end;
    // and what no reader should send is answered as the nearest range there is, never thrown at.
    [Theory]
    [InlineData(0, 100, new byte[] { 0, 1, 2, 3, 4, 5 }, true)]
    [InlineData(0, 6, new byte[] { 0, 1, 2, 3, 4, 5 }, true)]
    [InlineData(0, 4, new byte[] { 0, 1, 2, 3 }, false)]
    [InlineData(2, 100, new byte[] { 2, 3, 4, 5 }, true)]
    [InlineData(3, 2, new byte[] { 3, 4 }, false)]
    [InlineData(4, 10, new byte[] { 4, 5 }, true)]
    [InlineData(6, 4, new byte[0], true)]
    [InlineData(9, 4, new byte[0], true)]
    [InlineData(long.MaxValue, int.MaxValue, new byte[0], true)]
    [InlineData(-3, 2, new byte[] { 0, 1 }, false)]
    [InlineData(2, -1, new byte[0], false)]
    public void ARangeOfARenderedFile_IsItsBytes_ItsSizeAndWhetherItEnds(long offset, int length, byte[] bytes, bool eof)
    {
        BareBackend.Range([0, 1, 2, 3, 4, 5], offset, length).TryGetValue(out var range, out _).ShouldBeTrue();

        Convert.FromBase64String(range!.ContentBase64).ShouldBe(bytes);
        range.Eof.ShouldBe(eof);
        range.TotalBytes.ShouldBe(6);
    }

    [Fact]
    public void ARangeOfAnEmptyFile_IsItsEnd()
    {
        BareBackend.Range([], 0, 100).TryGetValue(out var range, out _).ShouldBeTrue();

        (range!.ContentBase64, range.Eof, range.TotalBytes).ShouldBe(("", true, 0));
    }

    private static FsSearchScan Scan(string query) => new()
    {
        Query = query,
        Regex = false,
        Path = "/",
        MaxResults = 50,
        ContextLines = 0,
        OutputMode = VfsTextSearchOutputMode.Content
    };

    private static ToolErrorResult? ErrorOf<T>(FsResult<T> result) where T : class =>
        result is FsResult<T>.Err err ? err.Error : null;
}