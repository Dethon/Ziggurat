using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.Config;
using Domain.Tools.Files;
using Domain.Tools.FileSystem;
using Infrastructure.Agents;
using Infrastructure.Clients;
using Microsoft.Extensions.AI;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Tools.FileSystem;

// A path that is not there, through the tools as a session offers them, over a real directory.
public sealed class NearbyNamesTests : IDisposable
{
    private const string Misspelt = "'/vault/notes' holds no 'shoping.md', only: shopping.md, travel.md, archive/.";

    private readonly string _root = Directory.CreateTempSubdirectory("nearby-names-").FullName;
    private readonly VirtualFileSystemRegistry _registry = new();

    public NearbyNamesTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "notes", "archive"));
        File.WriteAllText(Path.Combine(_root, "notes", "shopping.md"), "milk");
        File.WriteAllText(Path.Combine(_root, "notes", "travel.md"), "Lisbon");
        _registry.Mount(new FileSystemMount("vault", "/vault", "Notes"), new TextDiskFileSystem(
            "vault", "Notes", new LocalFileSystemClient(), new LibraryPathConfig(_root), null, Arriving.Aside).Held());
    }

    public void Dispose() => Directory.Delete(_root, true);

    public static TheoryData<string, string, string> CallsNamingWhatIsNotThere() => new()
    {
        { VfsFileReadTool.Name, """{"filePath":"/vault/notes/shoping.md"}""", Misspelt },
        { VfsTextEditTool.Name, """{"filePath":"/vault/notes/shoping.md","edits":[{"oldString":"a","newString":"b"}]}""", Misspelt },
        { VfsRemoveTool.Name, """{"path":"/vault/notes/shoping.md"}""", Misspelt },
        { VfsMoveTool.Name, """{"sourcePath":"/vault/notes/shoping.md","destinationPath":"/vault/notes/b.md"}""", Misspelt },
        { VfsCopyTool.Name, """{"sourcePath":"/vault/notes/shoping.md","destinationPath":"/vault/notes/b.md"}""", Misspelt },
        { VfsTextSearchTool.Name, """{"query":"milk","path":"/vault/notes/shoping.md"}""", Misspelt },
        // The part of the path that is wrong is the one named, however much stands under it.
        { VfsFileReadTool.Name, """{"filePath":"/vault/note/2026/list.md"}""", "'/vault' holds no 'note', only: notes/." },
        { VfsGlobFilesTool.Name, """{"basePath":"/vault/nots","pattern":"*"}""", "'/vault' holds no 'nots', only: notes/." },
        // What a write makes is never the thing missing: the directory it goes in is.
        { VfsTextCreateTool.Name, """{"filePath":"/vault/nots/new.md","content":"x","createDirectories":false}""", "'/vault' holds no 'nots', only: notes/." }
    };

    [Theory]
    [MemberData(nameof(CallsNamingWhatIsNotThere))]
    public async Task APathThatIsNotThere_IsAnsweredWithTheNamesThatAre(string tool, string arguments, string hint)
    {
        var answer = await CallAsync(tool, arguments);

        answer["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.NotFound, answer.ToJsonString());
        answer["hint"]?.GetValue<string>().ShouldBe(hint);
        answer["hint"].ShouldNotBeNull();
        // Kept with the metrics, which are not the household's alone.
        answer["message"]!.GetValue<string>().ShouldNotContain("shopping");
    }

    [Fact]
    public async Task OfManyNames_TheNearestAreGiven()
    {
        Enumerable.Range(0, 40).ToList().ForEach(i => File.WriteAllText(Path.Combine(_root, "notes", $"{i:00}.txt"), ""));

        var hint = (await CallAsync(VfsFileReadTool.Name, """{"filePath":"/vault/notes/Shopping list.md"}"""))["hint"]!.GetValue<string>();

        hint.ShouldStartWith("'/vault/notes' holds no 'Shopping list.md'. The nearest of its 43 names: shopping.md, ");
        hint.Split(", ").Length.ShouldBe(10);
    }

    // The listing is the glob tool's work, so an agent that could not have asked for it is not given it.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task WhereGlobIsNotOffered_OrWouldAskThePerson_NoNamesAreGiven(bool offered, bool unasked)
    {
        var enabled = offered ? null : new HashSet<string>([VfsFileReadTool.Key]);

        var answer = await CallAsync(
            VfsFileReadTool.Name, """{"filePath":"/vault/notes/shoping.md"}""", enabled,
            new ToolPermission(name => unasked || name != FileSystemToolFeature.Callable(VfsGlobFilesTool.Name)));

        answer["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.NotFound);
        answer["hint"].ShouldBeNull();
    }

    [Fact]
    public async Task ARefusalWithAHintOfItsOwn_KeepsIt()
    {
        var answer = await CallAsync(VfsFileReadTool.Name, """{"filePath":"/nowhere/a.md"}""");

        answer["hint"]!.GetValue<string>().ShouldContain("Virtual paths start at a mount point");
    }

    // A mount answers not-found for more than its path (an agent a schedule names), and a listing is one more
    // thing that can fail: neither says anything about names.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhereThePathIsThere_OrCannotBeListed_TheAnswerIsAsItWas(bool listed)
    {
        var backend = new Mock<IFileSystemBackend>();
        backend.Setup(b => b.ReadAsync("a.md", null, null, It.IsAny<CancellationToken>())).ReturnsAsync(FsError.NotFound<FsReadResult>("a.md"));
        var glob = backend.Setup(b => b.GlobAsync("", "*", It.IsAny<CancellationToken>()));
        if (listed)
        {
            glob.ReturnsAsync(new FsResult<FsGlobResult>.Ok(new FsGlobResult { Entries = ["/a.md"], Truncated = false, Total = 1 }));
        }
        else
        {
            glob.ThrowsAsync(new NotSupportedException("no listing"));
        }

        _registry.Mount(new FileSystemMount("odd", "/odd", "Odd"), backend.Object);

        var answer = await CallAsync(VfsFileReadTool.Name, """{"filePath":"/odd/a.md"}""");

        answer["message"]!.GetValue<string>().ShouldBe("Path not found: a.md");
        answer["hint"].ShouldBeNull();
        backend.Verify(b => b.GlobAsync("", "*", It.IsAny<CancellationToken>()), Times.Once);
    }

    private async Task<JsonNode> CallAsync(
        string tool, string arguments, IReadOnlySet<string>? enabled = null, ToolPermission? permission = null)
    {
        var function = new FileSystemToolFeature(_registry).GetTools(new FeatureConfig(EnabledTools: enabled))
            .Single(f => f.Name == FileSystemToolFeature.Callable(tool));
        var result = await function.InvokeAsync(new AIFunctionArguments(
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments)!.ToDictionary(a => a.Key, a => (object?)a.Value))
        {
            Context = new Dictionary<object, object?> { [ToolPermission.ContextKey] = permission ?? new ToolPermission(_ => true) }
        });
        return JsonSerializer.SerializeToNode(result)!;
    }
}