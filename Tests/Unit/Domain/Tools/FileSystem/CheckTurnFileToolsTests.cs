using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools.FileSystem;
using Infrastructure.Agents;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Tools.FileSystem;

// A check's ask must change nothing through any file tool the session offers: each tool is driven as the
// model calls it, with the check on its arguments as the approval client puts it there, against a mount that
// records every change it is asked to make. Every offered tool needs a case here, so a write tool added later
// cannot be offered to a check's ask without being mocked — the test names the one with no case.
public class CheckTurnFileToolsTests
{
    private static readonly IReadOnlyDictionary<string, string> _calls = new Dictionary<string, string>
    {
        [VfsFileReadTool.Name] = """{"filePath":"/home/a.md"}""",
        [VfsTextCreateTool.Name] = """{"filePath":"/home/b.md","content":"hi"}""",
        [VfsTextEditTool.Name] = """{"filePath":"/home/a.md","edits":[{"oldString":"hello","newString":"bye"}]}""",
        [VfsGlobFilesTool.Name] = """{"basePath":"/home","pattern":"*"}""",
        [VfsTextSearchTool.Name] = """{"query":"hello","directoryPath":"/home"}""",
        [VfsMoveTool.Name] = """{"sourcePath":"/home/a.md","destinationPath":"/home/c.md"}""",
        [VfsCopyTool.Name] = """{"sourcePath":"/home/a.md","destinationPath":"/home/c.md"}""",
        [VfsRemoveTool.Name] = """{"path":"/home/a.md"}""",
        [VfsExecTool.Name] = """{"path":"/home/light","command":"./turn_on brightness=50"}""",
        [VfsFileInfoTool.Name] = """{"path":"/home/a.md"}""",
        [VfsQueryTool.Name] = """{"path":"/home","sql":"select 1"}"""
    };

    // What each write tool's call is said back as, and nothing for a read.
    private static readonly IReadOnlyDictionary<string, string> _mocked = new Dictionary<string, string>
    {
        [VfsTextCreateTool.Name] = """{"operation":"create","path":"/home/b.md","mocked":true}""",
        [VfsTextEditTool.Name] = """{"operation":"edit","path":"/home/a.md","mocked":true}""",
        [VfsMoveTool.Name] = """{"operation":"move","path":"/home/a.md","destination":"/home/c.md","mocked":true}""",
        [VfsCopyTool.Name] = """{"operation":"copy","path":"/home/a.md","destination":"/home/c.md","mocked":true}""",
        [VfsRemoveTool.Name] = """{"operation":"remove","path":"/home/a.md","mocked":true}""",
        [VfsExecTool.Name] = """{"operation":"run","path":"/home/light/turn_on","args":["brightness=50"],"mocked":true}"""
    };

    public static TheoryData<string> EveryOfferedTool() =>
        new(Feature(new RecordingHome()).GetTools(new FeatureConfig()).Select(Leaf));

    [Theory]
    [MemberData(nameof(EveryOfferedTool))]
    public async Task EveryFileTool_InACheckAsk_ChangesNothing_AndSaysBackWhatItWouldHaveWritten(string tool)
    {
        _calls.ShouldContainKey(tool, $"{tool} has no case here: a check's ask would be offered it unjudged");
        var home = new RecordingHome();
        var check = new CheckTurn();
        var function = Feature(home).GetTools(new FeatureConfig()).Single(f => Leaf(f) == tool);

        var answer = JsonSerializer.SerializeToNode(await function.InvokeAsync(Arguments(_calls[tool], check)));

        home.Changes.ShouldBeEmpty($"{tool} changed the mount in a check's ask");
        var said = check.Drain().Select(w => JsonSerializer.Serialize(w, JsonSerializerOptions.Web)).ToList();
        if (_mocked.TryGetValue(tool, out var write))
        {
            answer!["mocked"]?.GetValue<bool>().ShouldBe(true, $"{tool} answered {answer.ToJsonString()}");
            said.ShouldBe([write]);
        }
        else
        {
            said.ShouldBeEmpty();
        }
    }

    // A mount that publishes its operations and not the tool's is refused as the real call would be — by the
    // mount, which a mocked call never reaches — and nothing is said back as written.
    [Fact]
    public async Task AWriteToAMountThatDoesNotPublishTheTool_IsRefusedUnsupported_AndSaidBackAsNothing()
    {
        var home = new RecordingHome();
        var registry = new VirtualFileSystemRegistry();
        registry.Mount(new FileSystemMount("home", "/home", "Read only") { Capabilities = [VfsFileReadTool.Name, VfsFileInfoTool.Name] }, home);
        var check = new CheckTurn();
        var create = new FileSystemToolFeature(registry).GetTools(new FeatureConfig()).Single(f => Leaf(f) == VfsTextCreateTool.Name);

        var answer = JsonSerializer.SerializeToNode(await create.InvokeAsync(Arguments(_calls[VfsTextCreateTool.Name], check)))!;

        answer["errorCode"]!.GetValue<string>().ShouldBe("unsupported_operation", answer.ToJsonString());
        home.Changes.ShouldBeEmpty();
        check.Drain().ShouldBeEmpty();
    }

    // Outside a check the same calls write: the mount is asked to make each change.
    [Fact]
    public async Task TheWriteTools_OutsideACheck_ChangeTheMount()
    {
        var home = new RecordingHome();
        var tools = Feature(home).GetTools(new FeatureConfig()).ToList();

        foreach (var tool in _mocked.Keys)
        {
            await tools.Single(f => Leaf(f) == tool).InvokeAsync(Arguments(_calls[tool], check: null));
        }

        home.Changes.ShouldBe(["create b.md", "edit a.md", "move a.md c.md", "copy a.md c.md", "delete a.md", "exec light ./turn_on brightness=50"],
            ignoreOrder: true);
    }

    private static FileSystemToolFeature Feature(RecordingHome home)
    {
        var registry = new VirtualFileSystemRegistry();
        registry.Mount(new FileSystemMount("home", "/home", "A home that records what it is asked to change"), home);
        return new FileSystemToolFeature(registry);
    }

    private static string Leaf(AIFunction function) => function.Name[(function.Name.LastIndexOf("__", StringComparison.Ordinal) + 2)..];

    private static AIFunctionArguments Arguments(string json, CheckTurn? check)
    {
        var values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!
            .ToDictionary(p => p.Key, p => (object?)p.Value);
        return new AIFunctionArguments(values)
        {
            Context = check is null ? null : new Dictionary<object, object?> { [CheckTurn.ContextKey] = check }
        };
    }

    // `a.md` holds "hello world"; `light` is a directory holding the action file `turn_on`; nothing else is there.
    private sealed class RecordingHome : FileSystemBackendBase
    {
        private readonly Lock _gate = new();
        private readonly List<string> _changes = [];

        public IReadOnlyList<string> Changes
        {
            get
            {
                lock (_gate)
                {
                    return [.. _changes];
                }
            }
        }

        public override string FilesystemName => "home";

        public override string DescribeMount => "A home.";

        private Task<FsResult<T>> Changed<T>(string change, T result) where T : class
        {
            lock (_gate)
            {
                _changes.Add(change);
            }

            return Task.FromResult<FsResult<T>>(new FsResult<T>.Ok(result));
        }

        public override Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct) =>
            Task.FromResult<FsResult<FsInfoResult>>(new FsResult<FsInfoResult>.Ok(path.Trim('/') switch
            {
                "a.md" => new FsInfoResult { Exists = true, Path = path, IsDirectory = false, Size = 11 },
                "light" => new FsInfoResult { Exists = true, Path = path, IsDirectory = true },
                "light/turn_on" => new FsInfoResult { Exists = true, Path = path, IsDirectory = false, Executable = true },
                _ => new FsInfoResult { Exists = false, Path = path }
            }));

        public override Task<FsResult<FsReadResult>> ReadAsync(string path, int? offset, int? limit, CancellationToken ct) =>
            Task.FromResult<FsResult<FsReadResult>>(new FsResult<FsReadResult>.Ok(new FsReadResult
            {
                FilePath = path, Content = "1: hello world", TotalLines = 1, Truncated = false
            }));

        public override async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksAsync(
            string path, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield return Encoding.UTF8.GetBytes("hello world");
        }

        public override Task<FsResult<FsGlobResult>> GlobAsync(string basePath, string pattern, CancellationToken ct) =>
            Task.FromResult<FsResult<FsGlobResult>>(new FsResult<FsGlobResult>.Ok(new FsGlobResult
            {
                Entries = ["a.md", "light/"], Truncated = false, Total = 2
            }));

        public override Task<FsResult<FsSearchResult>> SearchAsync(string query, bool regex, string? path,
            string? directoryPath, string? filePattern, int maxResults, int contextLines,
            VfsTextSearchOutputMode outputMode, CancellationToken ct) =>
            Task.FromResult<FsResult<FsSearchResult>>(new FsResult<FsSearchResult>.Ok(new FsSearchResult
            {
                Query = query, Regex = regex, Path = directoryPath ?? path ?? "", FilesSearched = 1, FilesWithMatches = 0, TotalMatches = 0,
                Truncated = false, Results = []
            }));

        public override Task<FsResult<FsQueryResult>> QueryAsync(string path, string sql, int maxRows, CancellationToken ct) =>
            Task.FromResult<FsResult<FsQueryResult>>(new FsResult<FsQueryResult>.Ok(new FsQueryResult
            {
                Path = path, Columns = [], Rows = [], RowCount = 0, Truncated = false
            }));

        public override Task<FsResult<FsCreateResult>> CreateAsync(
            string path, string content, bool overwrite, bool createDirectories, CancellationToken ct) =>
            Changed($"create {path}", new FsCreateResult { Status = "created", FilePath = path, Size = "2 B", Lines = 1 });

        public override Task<FsResult<FsEditResult>> EditAsync(string path, IReadOnlyList<TextEdit> edits, CancellationToken ct) =>
            Changed($"edit {path}", new FsEditResult { Status = "success", FilePath = path, TotalOccurrencesReplaced = 1, Edits = [] });

        public override Task<FsResult<FsMoveResult>> MoveAsync(string sourcePath, string destinationPath, CancellationToken ct) =>
            Changed($"move {sourcePath} {destinationPath}", new FsMoveResult { Status = "ok", Message = "Moved.", Source = sourcePath, Destination = destinationPath });

        public override Task<FsResult<FsCopyResult>> CopyAsync(string sourcePath, string destinationPath,
            bool overwrite, bool createDirectories, CancellationToken ct) =>
            Changed($"copy {sourcePath} {destinationPath}", new FsCopyResult { Status = "ok", Source = sourcePath, Destination = destinationPath, Bytes = 11 });

        public override Task<FsResult<FsRemoveResult>> DeleteAsync(string path, CancellationToken ct) =>
            Changed($"delete {path}", new FsRemoveResult { Status = "success", Message = "Removed.", OriginalPath = path, TrashPath = "" });

        public override Task<FsResult<FsExecResult>> ExecAsync(string path, string command, int? timeoutSeconds, CancellationToken ct) =>
            Changed($"exec {path} {command}", new FsExecResult
            {
                Stdout = "", Stderr = "", ExitCode = 0, Truncated = false, TimedOut = false, DurationMs = 1, Cwd = path
            });

        public override Task<long> WriteChunksAsync(string path, IAsyncEnumerable<ReadOnlyMemory<byte>> chunks,
            bool overwrite, bool createDirectories, CancellationToken ct)
        {
            lock (_gate)
            {
                _changes.Add($"write {path}");
            }

            return Task.FromResult(0L);
        }
    }
}