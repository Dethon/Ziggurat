using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.FileSystem;
using Infrastructure.Agents;
using Microsoft.Extensions.AI;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Tools.FileSystem;

public class FileSystemToolFeatureTests
{
    private readonly Mock<IVirtualFileSystemRegistry> _registry = new();
    private readonly FileSystemToolFeature _feature;

    public FileSystemToolFeatureTests()
    {
        _registry.Setup(r => r.GetMounts()).Returns([
            new FileSystemMount("library", "/library", "Personal document library")
        ]);
        _feature = new FileSystemToolFeature(_registry.Object);
    }

    // GetTools is a hand-written list sitting beside the one operation table, and nothing bound the
    // two together: an eleventh operation could join FileSystemOperations.All, be enabled by config
    // and produce no tool — half-existing, which is the thing that list exists to prevent.
    // FileSystemOperationsTests binds the two together; here each declared key is driven.
    public static TheoryData<string> DeclaredToolKeys() => new(FileSystemToolFeature.AllToolKeys);

    [Theory]
    [MemberData(nameof(DeclaredToolKeys))]
    public void GetTools_EachDeclaredKey_EnablesExactlyOneTool(string key)
    {
        var config = new FeatureConfig(EnabledTools: new HashSet<string>([key], StringComparer.OrdinalIgnoreCase));

        _feature.GetTools(config).Count().ShouldBe(1);
    }

    [Fact]
    public void GetTools_FilteredEnabledTools_ReturnsOnlyMatching()
    {
        var config = new FeatureConfig(
            EnabledTools: new HashSet<string>(["read", "move"], StringComparer.OrdinalIgnoreCase));
        var tools = _feature.GetTools(config).ToList();

        tools.Count.ShouldBe(2);
        tools.Select(t => t.Name).ShouldContain("domain__filesystem__file_read");
        tools.Select(t => t.Name).ShouldContain("domain__filesystem__move");
    }

    // `where` is offered where a mount answers it, by name of its table, and no session without one pays for it or can try it.
    [Fact]
    public async Task GetTools_Move_OffersWhere_OnlyBesideAMountWithATableForIt()
    {
        moving().JsonSchema.GetProperty("properties").TryGetProperty("where", out _).ShouldBeFalse();
        moving().Description.ShouldNotContain("`where`");
        _feature.Prompt!.ShouldNotContain("`where`");
        _registry.Setup(r => r.Resolve(It.IsAny<string>())).Returns<string>(path =>
            new FsResult<FileSystemResolution>.Ok(new FileSystemResolution(Mock.Of<IFileSystemBackend>(), path, "/library")));
        (await moving().InvokeAsync(new AIFunctionArguments { ["sourcePath"] = "/library/a", ["destinationPath"] = "/library/b", ["where"] = "x = 1" }))
            .ShouldBeOfType<JsonElement>().GetProperty("errorCode").GetString().ShouldBe(ToolError.Codes.UnsupportedOperation);

        _registry.Setup(r => r.GetMounts()).Returns([
            new FileSystemMount("library", "/library", "Books."), new FileSystemMount("post", "/post", "Letters.") { MoveTable = "letters" }
        ]);

        moving().JsonSchema.GetProperty("properties").TryGetProperty("where", out _).ShouldBeTrue();
        moving().Description.ShouldContain("/post (`letters`)");
        _feature.Prompt!.Split('\n').ShouldContain("  - `where` of domain__filesystem__move picks by its table `letters`");

        AIFunction moving() => _feature.GetTools(new FeatureConfig(EnabledTools: new HashSet<string>(["move"], StringComparer.OrdinalIgnoreCase))).Single();
    }

    // The model's exec call that named only its command failed in argument binding ("missing a value for
    // the required parameter 'path'"), so the tool as offered asks for no path and binds a call without one.
    [Fact]
    public async Task GetTools_Exec_TakesACallNamingOnlyItsCommand()
    {
        var registry = new VirtualFileSystemRegistry();
        var sandbox = new Mock<IFileSystemBackend>();
        sandbox.Setup(b => b.ExecAsync("home/sandbox_user", "ls", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FsResult<FsExecResult>.Ok(new FsExecResult
            {
                Stdout = "", Stderr = "", ExitCode = 0, Truncated = false, TimedOut = false, DurationMs = 1, Cwd = "home/sandbox_user"
            }));
        registry.Mount(new FileSystemMount("sandbox", "/sandbox", "s")
        {
            ShellReach = ShellReach.Contained, Workspace = "home/sandbox_user"
        }, sandbox.Object);
        var exec = new FileSystemToolFeature(registry)
            .GetTools(new FeatureConfig(EnabledTools: new HashSet<string>([VfsExecTool.Key], StringComparer.OrdinalIgnoreCase)))
            .Single();

        var required = exec.JsonSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToList();
        var result = await exec.InvokeAsync(new AIFunctionArguments { ["command"] = "ls" });

        required.ShouldBe(["command"]);
        JsonSerializer.Serialize(result).ShouldContain("/sandbox/home/sandbox_user");
    }

    // The exec the session offers carries where each call would run, off this session's own mounts,
    // so the approval client can screen a call without guessing which session it came from.
    [Fact]
    public void GetTools_Exec_CarriesTheReachOfTheMountEachPathLandsOn()
    {
        var registry = new VirtualFileSystemRegistry();
        registry.Mount(new FileSystemMount("sandbox", "/sandbox", "s") { ShellReach = ShellReach.Contained }, Mock.Of<IFileSystemBackend>());
        registry.Mount(new FileSystemMount("laptop", "outpost:laptop", "l") { ShellReach = ShellReach.Host }, Mock.Of<IFileSystemBackend>());
        registry.Mount(new FileSystemMount("ha", "/ha", "h"), Mock.Of<IFileSystemBackend>());
        var config = new FeatureConfig(EnabledTools: new HashSet<string>(["exec", "read"], StringComparer.OrdinalIgnoreCase));

        var tools = new FileSystemToolFeature(registry).GetTools(config).ToList();

        var reach = tools.Single(t => t.Name == "domain__filesystem__exec").GetService<ExecReach>().ShouldNotBeNull();
        reach.Of("/sandbox/home/sandbox_user", "ls").ShouldBe(ShellReach.Contained);
        reach.Of("OUTPOST:Laptop/home/someone", "ls").ShouldBe(ShellReach.Host);
        reach.Of("/laptop", "ls").ShouldBeNull();
        reach.Of("/ha", "ls").ShouldBeNull();
        reach.Of("/nowhere", "ls").ShouldBeNull();
        tools.Single(t => t.Name == "domain__filesystem__file_read").GetService<ExecReach>().ShouldBeNull();
    }

    [Fact]
    public void Prompt_SaysAnUnmountedPathIsAnsweredRatherThanHunted()
    {
        // The eval found this: asked about /media/Movies with no such mount, the model paid two
        // workers and a file:// browse before saying it could not reach it. The section has to say
        // that the answer for such a path is a sentence, not a hunt through other tools.
        _feature.Prompt.ShouldNotBeNull();
        _feature.Prompt.ShouldContain("starts under none of these mounts");
        _feature.Prompt.ShouldContain("not reachable in this session");
    }

    // The default _registry mount is on the tree and carries no capabilities.
    [Fact]
    public void Prompt_ListsTheMount_WithNoOperationsLineAndNoMachines()
    {
        _feature.Prompt.ShouldNotBeNull();
        _feature.Prompt.ShouldContain("/library");
        _feature.Prompt.ShouldContain("Personal document library");
        _feature.Prompt.ShouldNotContain("operations:");
        _feature.Prompt.ShouldNotContain("outpost");
        _feature.Prompt.ShouldNotContain("Other machines");
    }

    [Fact]
    public void Prompt_ReturnsNull_WhenNoMounts()
    {
        var emptyRegistry = new Mock<IVirtualFileSystemRegistry>();
        emptyRegistry.Setup(r => r.GetMounts()).Returns([]);
        var feature = new FileSystemToolFeature(emptyRegistry.Object);

        feature.Prompt.ShouldBeNull();
    }

    // This is the one prompt built per agent from its actual mount set, so its fixed text must
    // hold for any of them. Mount-choice guidance arrived here from mcp-vault as a hard-coded
    // vault-vs-sandbox table; stated that way it is wrong for an agent mounting neither, and the
    // mistake reads as normal prose in review. The mounts here are named nothing of the sort, so
    // either name appearing in the output can only have come from the fixed text.
    [Fact]
    public void Prompt_NamesNoDeploymentSpecificMount()
    {
        var registry = new Mock<IVirtualFileSystemRegistry>();
        registry.Setup(r => r.GetMounts()).Returns([
            new FileSystemMount("notes", "/notes", "Notes") { Capabilities = ["file_read", "text_edit"] },
            new FileSystemMount("box", "/box", "Box") { Capabilities = ["file_read", "exec"] }
        ]);
        var feature = new FileSystemToolFeature(registry.Object);

        feature.Prompt.ShouldNotBeNull();
        feature.Prompt.ShouldNotContain("vault");
        feature.Prompt.ShouldNotContain("sandbox");
    }

    // An outpost is somebody's own computer, not a folder of the agent's: listed beside the vault it
    // read as one more branch of the tree, and a person's laptop is the last place a guess about
    // where a file lives should land. So the machines get a heading of their own that says what they
    // are, and the tree's list holds only the tree.
    [Fact]
    public void Prompt_PresentsOutpostsAsSeparateMachines()
    {
        var registry = new Mock<IVirtualFileSystemRegistry>();
        registry.Setup(r => r.GetMounts()).Returns([
            new FileSystemMount("notes", "/notes", "Notes"),
            new FileSystemMount("laptop", "outpost:laptop", "A laptop") { Capabilities = ["file_read", "exec"] }
        ]);

        var prompt = new FileSystemToolFeature(registry.Object).Prompt.ShouldNotBeNull();

        var machines = prompt.IndexOf("### Other machines", StringComparison.Ordinal);
        machines.ShouldBeGreaterThan(prompt.IndexOf("- `/notes` — Notes", StringComparison.Ordinal));
        prompt.IndexOf("- `outpost:laptop` — A laptop", StringComparison.Ordinal).ShouldBeGreaterThan(machines);
        prompt.ShouldContain("separate computer");
        prompt.ShouldContain("`outpost:<NAME>/");
        prompt.ShouldContain("operations: domain__filesystem__file_read, domain__filesystem__exec");
    }

    // The prompt promises the model that errors arrive as data, and warns it specifically about
    // bare paths. Resolution used to throw, so the mistake the prompt warns about broke the promise
    // at every tool site at once. Every tool the feature produces is checked here.
    public static TheoryData<string, Dictionary<string, object?>> UnmountedPathCalls() => new()
    {
        { "file_read", new() { ["filePath"] = "/notes/x.md" } },
        { "text_create", new() { ["filePath"] = "/notes/x.md", ["content"] = "hi" } },
        {
            "text_edit",
            new()
            {
                ["filePath"] = "/notes/x.md",
                ["edits"] = JsonNode.Parse("""[{"oldString":"a","newString":"b"}]""")
            }
        },
        { "glob", new() { ["basePath"] = "/notes", ["pattern"] = "*" } },
        { "text_search", new() { ["query"] = "q", ["path"] = "/notes/x.md" } },
        { "move", new() { ["sourcePath"] = "/notes/x.md", ["destinationPath"] = "/notes/y.md" } },
        { "copy", new() { ["sourcePath"] = "/notes/x.md", ["destinationPath"] = "/notes/y.md" } },
        { "remove", new() { ["path"] = "/notes/x.md" } },
        { "exec", new() { ["path"] = "/notes", ["command"] = "ls" } },
        { "file_info", new() { ["path"] = "/notes/x.md" } }
    };

    [Theory]
    [MemberData(nameof(UnmountedPathCalls))]
    public async Task GetTools_UnmountedPath_ReturnsAnErrorEnvelopeRatherThanThrowing(
        string toolName, Dictionary<string, object?> arguments)
    {
        var registry = new VirtualFileSystemRegistry();
        registry.Mount(new FileSystemMount("library", "/library", "Library"), Mock.Of<IFileSystemBackend>());
        var tool = new FileSystemToolFeature(registry)
            .GetTools(new FeatureConfig())
            .Single(t => t.Name == $"domain__filesystem__{toolName}");

        var result = await tool.InvokeAsync(new AIFunctionArguments(arguments));

        var json = JsonSerializer.Serialize(result);
        json.ShouldContain("\"ok\":false");
        json.ShouldContain("/notes");
        json.ShouldContain("/library");
    }

    // A destination on no mount is as likely a mistake as a source, and the transfer tools resolve
    // both, so neither resolution may throw.
    [Theory]
    [InlineData("move")]
    [InlineData("copy")]
    public async Task GetTools_UnmountedDestination_ReturnsAnErrorEnvelope(string toolName)
    {
        var registry = new VirtualFileSystemRegistry();
        registry.Mount(new FileSystemMount("library", "/library", "Library"), Mock.Of<IFileSystemBackend>());
        var tool = new FileSystemToolFeature(registry)
            .GetTools(new FeatureConfig())
            .Single(t => t.Name == $"domain__filesystem__{toolName}");

        var result = await tool.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["sourcePath"] = "/library/x.md",
            ["destinationPath"] = "/notes/y.md"
        }));

        JsonSerializer.Serialize(result).ShouldContain("\"ok\":false");
    }
}