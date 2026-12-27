using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.Config;
using Domain.Tools.Files;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Files;

// The mount publishes its workspace in its own coordinates — relative to the configured root —
// and landing composes the target from it (ADR 0025). Trimming slashes off an absolute directory
// is only right when the root is "/": under any other root the published workspace resolves to a
// directory outside the volume, which createDirectories then quietly makes true.
public class SandboxFileSystemTests
{
    [Theory]
    [InlineData("/", "workspace", "home/sandbox_user")]
    [InlineData("/srv/jail", "workspace", "home/sandbox_user")]
    public void TheWorkspaceAndTheHome_ArePublishedRelativeToTheConfiguredRoot(
        string containerRoot, string workspace, string shared)
    {
        var sandbox = Sandbox(containerRoot);

        sandbox.Workspace.ShouldBe(workspace);
        sandbox.Shared.ShouldBe(shared);
    }

    // A directory that does not sit under the root has no spelling in the root's coordinates, and
    // one equal to the root would publish the mount root as the workspace — the silent fallback
    // ADR 0025 exists to remove. Both are configuration errors, and a server must refuse to start
    // rather than land every attachment somewhere it does not mean.
    [Theory]
    [InlineData("/home/sandbox_user", "/srv/jail/workspace", "/srv/jail/workspaces")]
    [InlineData("/srv/jail/home", "/srv/jail", "/srv/jail/workspaces")]
    [InlineData("/srv/jail/home", "/srv/jail/workspace", "/srv/jail/../elsewhere")]
    public void ADirectoryNotUnderTheRoot_FailsAtConstruction(string home, string workspace, string workspaces)
    {
        Should.Throw<ArgumentException>(() => new SandboxFileSystem("sandbox", "a sandbox", Mock.Of<IFileSystemClient>(),
            new LibraryPathConfig("/srv/jail"), Mock.Of<ICommandRunner>(),
            new SandboxDirectories(home, workspace, workspaces, "/srv/jail/tmp", "/srv/jail/tmps"), Arriving.Aside));
    }

    // The call token rides the call's `_meta`, and the mount as that caller sees it hands it to
    // the runner — the launcher, which gives it to the call's daemon and to nothing the command can
    // read. A call that carried none runs with no bridge. The conversation rides there too, and
    // reaches the runner as its key: what the launcher tells one conversation's command from
    // another's by.
    [Fact]
    public async Task AnExec_HandsTheRunnerItsCallersConversationAndToken()
    {
        var runner = new Mock<ICommandRunner>();
        var grant = new VfsBridgeGrant("tok-1");
        var sandbox = Sandbox("/", runner.Object);
        var key = CommandSession.TryOf(TestTurns.Of("7:42"));

        await sandbox.For(new FileSystemCaller(TestTurns.Of("7:42"), grant)).ExecAsync("", "ls /vault", null, CancellationToken.None);
        await sandbox.For(new FileSystemCaller(TestTurns.Of("7:42"), null)).ExecAsync("", "ls", null, CancellationToken.None);

        runner.Verify(r => r.RunAsync("", "ls /vault", null, key, grant, It.IsAny<CancellationToken>()), Times.Once);
        runner.Verify(r => r.RunAsync("", "ls", null, key, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    // Each conversation's files and commands are its own, so a call that names no conversation has
    // nowhere to act: refused by name, as the envelope every file tool answers with, rather than
    // served out of a place every such call would share.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ACallNamingNoConversation_IsRefusedByName(string? conversationId)
    {
        var caller = new FileSystemCaller(conversationId is null ? null : TestTurns.Of(conversationId), null);

        var refused = Should.Throw<FileSystemOperationException>(() => Sandbox("/").For(caller));

        refused.Error.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
        refused.Error.Message.ShouldContain("names no conversation");
    }

    private static SandboxFileSystem Sandbox(string containerRoot, ICommandRunner? runner = null) =>
        new("sandbox", "a sandbox", Mock.Of<IFileSystemClient>(),
            new LibraryPathConfig(containerRoot), runner ?? Mock.Of<ICommandRunner>(),
            new SandboxDirectories(
                Path.Combine(containerRoot, "home/sandbox_user"), Path.Combine(containerRoot, "workspace"),
                Path.Combine(containerRoot, "workspaces"), Path.Combine(containerRoot, "tmp"),
                Path.Combine(containerRoot, "tmps")), Arriving.Aside);
}