using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.Files;
using Domain.Tools.FileSystem;
using Infrastructure.Agents;
using Infrastructure.Agents.Mcp;
using Infrastructure.Clients;
using Infrastructure.Clients.Bash;
using Infrastructure.Utils;
using McpServerOutpost.Modules;
using McpServerOutpost.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Server;
using Shouldly;

namespace Tests.Unit.McpServers;

// Exposing somebody's files must not imply exposing a shell on their computer, so exec is off
// unless its operator asked. The trap this is built around: a backend advertises an operation by
// overriding it and the registrar reflects over the type, so a constructor argument could never
// switch exec off — the outpost registers one of two backend types instead.
public sealed class OutpostExecTests : IDisposable
{
    private const string Mount = "outpost:laptop";

    private readonly string _machine = Directory.CreateTempSubdirectory("outpost-exec-").FullName;
    private readonly string _workingDirectory;

    public OutpostExecTests()
    {
        _workingDirectory = Path.Combine(_machine, "project");
        Directory.CreateDirectory(_workingDirectory);
    }

    public void Dispose() => Directory.Delete(_machine, recursive: true);

    [Fact]
    public void WithExecOff_TheModelIsNotOfferedTheToolAtAll()
    {
        RegisteredFileSystemTools(exec: false).ShouldNotContain("fs_exec");
    }

    [Fact]
    public void WithExecOn_TheServerAdvertisesIt()
    {
        RegisteredFileSystemTools(exec: true).ShouldContain("fs_exec");
    }

    // The mount point means this outpost's working directory rather than the machine's root: an
    // outpost's root is somebody's whole computer, and a command landing there because the caller
    // named no directory is not what its operator asked for.
    [Fact]
    public async Task ACommandAtTheMountPoint_RunsInTheWorkingDirectory()
    {
        var result = await new VfsExecTool(Registry(jailed: false)).RunAsync(Mount, "pwd");

        result.ShouldBeOk()["stdout"]!.GetValue<string>().Trim().ShouldBe(Physical(_workingDirectory));
    }

    // Answered in virtual coordinates like any other path the caller did not name.
    [Fact]
    public async Task TheReportedWorkingDirectory_IsAVirtualPath()
    {
        var result = await new VfsExecTool(Registry(jailed: false)).RunAsync(Mount, "true");

        result.ShouldBeOk()["cwd"]!.GetValue<string>().ShouldBe(Mount + _workingDirectory);
    }

    [Fact]
    public async Task AJailedExecOutpost_RefusesToRunOutsideItsWorkingDirectory()
    {
        var result = await new VfsExecTool(Registry(jailed: true)).RunAsync(Mount + _machine, "pwd");

        result.ShouldBeError(ToolError.Codes.InvalidArgument);
    }

    [Fact]
    public async Task AnUnjailedExecOutpost_RunsWhereverItIsPointed()
    {
        var result = await new VfsExecTool(Registry(jailed: false)).RunAsync(Mount + _machine, "pwd");

        result.ShouldBeOk()["stdout"]!.GetValue<string>().Trim().ShouldBe(Physical(_machine));
    }

    // Generated from the same flag that decides the behaviour, so the prose cannot claim a shell
    // the machine does not offer.
    [Fact]
    public void TheGeneratedDescription_SaysWhetherCommandsCanBeRun()
    {
        Executing(jailed: false).DescribeMount.ShouldContain("Commands can be run");
        Plain().DescribeMount.ShouldContain("Commands cannot be run");
    }

    // The exec screen reads the reach off whichever mount a path resolves to, so the machine
    // address has to resolve to the machine: a command bound for somebody's computer keeps the
    // scrutiny it is owed under the spelling the model actually uses.
    [Fact]
    public void AnExecAtTheMachineAddress_ReachesTheHost()
    {
        var outpost = Executing(jailed: false);
        var registry = new VirtualFileSystemRegistry();
        registry.Mount(
            McpFileSystemDiscovery.ReadMount(FileSystemServerResource.Describe(outpost), new HashSet<string> { "fs_exec" })!.Mount,
            outpost.Held());

        ExecReach.Over(registry).Of($"outpost:laptop{_workingDirectory}", "./build").ShouldBe(ShellReach.Host);
    }

    [Fact]
    public void APlainOutpost_HasNoShell()
    {
        Plain().ShellReach.ShouldBeNull();
    }

    // The whole reason a mount declares its own landing target: an exec-capable outpost would
    // otherwise have started receiving a person's attachments onto their own machine.
    [Fact]
    public async Task AnExecCapableOutpostBesideASandbox_StillSendsAttachmentsToTheSandbox()
    {
        var sandbox = new LandingSandbox();
        var registry = new VirtualFileSystemRegistry();
        registry.Mount(
            new FileSystemMount("sandbox", "/sandbox", "a sandbox")
            {
                Capabilities = [VfsExecTool.Name], Workspace = "home/sandbox_user", IsLandingTarget = true
            },
            sandbox.Held());
        var outpost = Executing(jailed: false);
        registry.Mount(
            new FileSystemMount("laptop", Mount, outpost.DescribeMount)
            {
                Capabilities = [VfsExecTool.Name],
                Workspace = outpost.Workspace,
                IsLandingTarget = outpost.IsLandingTarget
            },
            outpost.Held());

        var outcome = await AttachmentLanding.LandAsync(
            new AttachmentLanding.Landing(
                registry,
                [new AttachmentReference { Id = "7-42/a", FileName = "photo.png", MediaType = "image/png", SizeBytes = 4 }],
                (_, _) => Task.FromResult<byte[]?>([1, 2, 3, 4]),
                TestTurns.Of("7:42"),
                "7:42",
                "m1"),
            NullLogger.Instance,
            CancellationToken.None);

        outcome.Landed.ShouldHaveSingleItem().ShouldStartWith("/sandbox/");
        sandbox.Writes.ShouldHaveSingleItem();
        Directory.EnumerateFileSystemEntries(_workingDirectory).ShouldBeEmpty();
    }

    // The credential opens the machine's tunnel, and a command's output is a model's to read.
    [Fact]
    public async Task ACommand_IsNotHandedTheCredential_AndIsHandedTheRest()
    {
        // Unique per run, so planting them in this process cannot reach any other test.
        var (secret, other) = ($"PLANTED_{Guid.NewGuid():N}", $"PLANTED_{Guid.NewGuid():N}");
        Environment.SetEnvironmentVariable(secret, Credential);
        Environment.SetEnvironmentVariable(other, "kept");
        try
        {
            using var provider = Outpost(exec: true, workingDirectory: _workingDirectory);

            var result = await provider.GetRequiredService<ICommandRunner>()
                .RunAsync(_workingDirectory, "env", null, null, null, CancellationToken.None);

            var said = result.ToNode()["stdout"]!.GetValue<string>();
            said.ShouldNotContain(Credential);
            said.ShouldContain($"{other}=kept");
        }
        finally
        {
            Environment.SetEnvironmentVariable(secret, null);
            Environment.SetEnvironmentVariable(other, null);
        }
    }

    private const string Credential = "minted-for-outpost-laptop";

    private static ServiceProvider Outpost(bool exec, string workingDirectory = "/home/someone/project")
    {
        var services = new ServiceCollection();
        services.ConfigureMcp(new OutpostSettings
        {
            Name = "laptop",
            WorkingDirectory = workingDirectory,
            Exec = exec,
            Hub = "https://assistants.example",
            Credential = Credential
        });
        return services.BuildServiceProvider();
    }

    private static IReadOnlyList<string> RegisteredFileSystemTools(bool exec)
    {
        using var provider = Outpost(exec);

        return
        [
            .. provider.GetServices<McpServerTool>()
                .Select(tool => tool.ProtocolTool.Name)
                .Where(FileSystemOperations.ToolNames.Contains)
        ];
    }

    // The temp directory can sit behind a symlink (/tmp on a mac, /var/folders), and `pwd` reports
    // where the shell really is.
    private static string Physical(string path) => new DirectoryInfo(path).ResolveLinkTarget(true)?.FullName ?? path;

    private OutpostFileSystem Plain() =>
        new("laptop", new LocalFileSystemClient(), _workingDirectory, [".md"]);

    private ExecutingOutpostFileSystem Executing(bool jailed) =>
        new("laptop", new LocalFileSystemClient(), _workingDirectory, [".md"], jailed,
            new BashRunner(new BashRunnerOptions
            {
                ContainerRoot = OutpostFileSystem.MountRoot,
                DefaultTimeoutSeconds = 10,
                MaxTimeoutSeconds = 30,
                OutputCapBytes = 65536
            }));

    private VirtualFileSystemRegistry Registry(bool jailed)
    {
        var registry = new VirtualFileSystemRegistry();
        var backend = Executing(jailed);
        registry.Mount(new FileSystemMount("laptop", Mount, backend.DescribeMount), backend.Held());
        return registry;
    }

    private sealed class LandingSandbox : FileSystemBackendBase
    {
        public List<string> Writes { get; } = [];

        public override string FilesystemName => "sandbox";
        public override string DescribeMount => "a sandbox";
        public override bool IsLandingTarget => true;
        public override string Workspace => "home/sandbox_user";

        public override Task<FsResult<FsBlobWriteResult>> WriteBlobAsync(
            string path, string contentBase64, long offset, bool overwrite, bool createDirectories, CancellationToken ct)
        {
            var bytes = Convert.FromBase64String(contentBase64);
            Writes.Add(path);
            return Task.FromResult<FsResult<FsBlobWriteResult>>(new FsResult<FsBlobWriteResult>.Ok(
                new FsBlobWriteResult { Path = path, BytesWritten = bytes.Length, TotalBytes = offset + bytes.Length }));
        }

        public override Task<FsResult<FsExecResult>> ExecAsync(
            string path, string command, int? timeoutSeconds, CancellationToken ct) =>
            throw new NotSupportedException("nothing in this test runs a command in the sandbox");
    }
}