using Domain.Contracts;
using Domain.DTOs;
using Domain.Tools;
using Domain.Tools.FileSystem;
using Infrastructure.Agents;
using Microsoft.Extensions.AI;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Tools.FileSystem;

// Which of a session's file tool calls their person is asked about every time, read off each call's own arguments by
// what the mounts publish (AskedEachTimePaths).
public class AskedEachTimeCallsTests
{
    private static IVirtualFileSystemRegistry Mounts(bool sandbox = true)
    {
        var registry = new VirtualFileSystemRegistry();
        registry.Mount(new FileSystemMount("mail", "/mail", "m")
        {
            Capabilities = ["file_read", "text_create", "exec"],
            AskedEachTime = new AskedEachTimePaths(["rules/**"], ["drafts/*/send"])
        }, Mock.Of<IFileSystemBackend>());
        registry.Mount(new FileSystemMount("vault", "/vault", "v"), Mock.Of<IFileSystemBackend>());
        if (sandbox)
        {
            registry.Mount(
                new FileSystemMount("sandbox", "/sandbox", "s") { ShellReach = ShellReach.Contained, Workspace = "home" },
                Mock.Of<IFileSystemBackend>());
        }

        return registry;
    }

    private static bool Asked(IVirtualFileSystemRegistry registry, string tool, params (string Name, string Value)[] arguments)
    {
        var function = new FileSystemToolFeature(registry, bridge: Mock.Of<IVfsBridge>())
            .GetTools(new FeatureConfig()).Single(t => t.Name == FileSystemToolFeature.Callable(tool));
        return AskedEachTime.Of(function, arguments.ToDictionary(a => a.Name, a => (object?)a.Value));
    }

    // What a tool declares it touches is the one list of what it changes, so a tool that changes a path without being
    // asked about here, on the function or at the bridge, is found by its own word.
    [Fact]
    public void EveryToolThatChangesAPath_IsAskedAboutIt()
    {
        var call = new[] { "filePath", "path", "sourcePath", "destinationPath", "basePath" }
            .ToDictionary(name => name, _ => (object?)"/mail/rules/bank.json");
        var changing = new FileSystemToolFeature(Mounts()).GetTools(new FeatureConfig())
            .Where(tool => FootprintDeclaration.Of(tool, call).Claims.Any(claim => claim.Changes))
            .Where(tool => tool.Name != FileSystemToolFeature.Callable(VfsExecTool.Name))
            .ToList();

        changing.Select(tool => tool.Name).ShouldBe(AskedEachTimeCalls.Changing.Select(FileSystemToolFeature.Callable), ignoreOrder: true);
        changing.ShouldAllBe(tool => AskedEachTime.Of(tool, call));
    }

    [Theory]
    [InlineData(VfsTextCreateTool.Name, "filePath")]
    [InlineData(VfsTextEditTool.Name, "filePath")]
    [InlineData(VfsRemoveTool.Name, "path")]
    public void AWrite_IsAskedAbout_WhereItsMountSaysSo(string tool, string argument)
    {
        Asked(Mounts(), tool, (argument, "/mail/rules/bank.json")).ShouldBeTrue();
        Asked(Mounts(), tool, (argument, "/MAIL/rules/bank.json")).ShouldBeTrue();
        Asked(Mounts(), tool, (argument, "/mail/drafts/a/draft.md")).ShouldBeFalse();
        Asked(Mounts(), tool, (argument, "/vault/rules/bank.json")).ShouldBeFalse();
        Asked(Mounts(), tool, (argument, "/nowhere/rules/bank.json")).ShouldBeFalse();
    }

    // Out of the rules is a rule gone, into them a rule made.
    [Theory]
    [InlineData("/mail/rules/bank.json", "/vault/bank.json", true)]
    [InlineData("/vault/bank.json", "/mail/rules/bank.json", true)]
    [InlineData("/vault/a.md", "/vault/b.md", false)]
    public void AMove_IsJudgedByBothItsEnds(string from, string to, bool asked) =>
        Asked(Mounts(), VfsMoveTool.Name, ("sourcePath", from), ("destinationPath", to)).ShouldBe(asked);

    [Theory]
    [InlineData("/mail/rules/bank.json", "/vault/bank.json", false)]
    [InlineData("/vault/bank.json", "/mail/rules/bank.json", true)]
    public void ACopy_IsJudgedByWhereItWrites(string from, string to, bool asked) =>
        Asked(Mounts(), VfsCopyTool.Name, ("sourcePath", from), ("destinationPath", to)).ShouldBe(asked);

    [Theory]
    [InlineData(VfsFileReadTool.Name, "filePath")]
    [InlineData(VfsFileInfoTool.Name, "path")]
    [InlineData(VfsGlobFilesTool.Name, "basePath")]
    public void Reading_IsNeverAskedAboutEachTime(string tool, string argument) =>
        Asked(Mounts(), tool, (argument, "/mail/rules/bank.json")).ShouldBeFalse();

    // Every mount runs an action file from its directory and at its own path alike, and at another action's own path as
    // from the directory it is in.
    [Theory]
    [InlineData("/mail/drafts/lunch", "./send", true)]
    [InlineData("/mail/drafts/lunch/", "./send now", true)]
    [InlineData("/mail/drafts/lunch/send", "./send", true)]
    [InlineData("/mail/drafts/lunch/preview", "./send", true)]
    [InlineData("/mail/drafts/lunch", "./preview", false)]
    [InlineData("/mail/inbox/lunch", "./send", false)]
    [InlineData("/vault/drafts/lunch", "./send", false)]
    public void AnActionFilesRun_IsAskedAbout_FromItsDirectoryOrByItsOwnPath(string path, string command, bool asked)
    {
        Asked(Mounts(), VfsExecTool.Name, ("path", path), ("command", command)).ShouldBe(asked);
        Asked(Mounts(sandbox: false), VfsExecTool.Name, ("path", path), ("command", command)).ShouldBe(asked);
    }

    // Any other line runs in the sandbox, where the bridge refuses the action. With no sandbox it goes to the mount as
    // it is, and what the mount makes of it nobody here can say: asked wherever such an action could be meant.
    [Theory]
    [InlineData("/mail/drafts/lunch", "./send && echo sent")]
    [InlineData("/mail/drafts/lunch", "send")]
    [InlineData("/mail/drafts/lunch/preview", "'./send'")]
    public void AnyOtherLine_IsAskedAbout_OnlyWithNoSandboxToRunItIn(string path, string command)
    {
        Asked(Mounts(), VfsExecTool.Name, ("path", path), ("command", command)).ShouldBeFalse();
        Asked(Mounts(sandbox: false), VfsExecTool.Name, ("path", path), ("command", command)).ShouldBeTrue();
    }

    [Fact]
    public void ACommandInTheSandbox_IsNotAskedAboutEachTime()
    {
        Asked(Mounts(), VfsExecTool.Name, ("path", "/sandbox/home"), ("command", "/mail/drafts/lunch/send")).ShouldBeFalse();
        Asked(Mounts(), VfsExecTool.Name, ("command", "./send")).ShouldBeFalse();
    }
}