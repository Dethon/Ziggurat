using System.Runtime.CompilerServices;
using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Prompts;
using Domain.Tools.Config;
using Domain.Tools.Downloads.Vfs;
using Domain.Tools.Files;
using Domain.Tools.HomeAssistant.Vfs;
using Domain.Tools.Printing;
using Domain.Tools.Printing.Vfs;
using Domain.Tools.Scheduling.Vfs;
using Domain.Tools.Sugary.Vfs;
using Domain.Tools.Sugary.Watches;
using Domain.Tools.Timers.Vfs;
using Domain.Tools.Web.Vfs;
using Infrastructure.Agents.Mcp;
using Infrastructure.Utils;
using McpServerApps.Settings;
using McpServerApps.Store;
using McpServerApps.Vfs;
using McpServerSandbox.McpPrompts;
using McpServerSugary.Tables;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Moq;
using Shouldly;
using Tests.Integration.McpServers;

namespace Tests.Unit.Infrastructure;

// The point of the whole feature: for every filesystem, the operations its backend overrides, the
// operations its resource publishes and the capabilities its mount gets are the same set, and a
// server's fs_* tools are the union of its filesystems' — a server may serve several.
// A server that registered a tool its backend does not implement fails here — which is how the
// timers move lie was found: fs_move was advertised by a method that only said "unsupported".
public class FileSystemServerConformanceTests
{
    // Mount name, the id of the server that publishes it in the one server table, and the backend
    // behind it.
    public static TheoryData<string, string, Type> Backends() => new()
    {
        { "timers", "timers", typeof(TimerFileSystem) },
        { "schedules", "scheduling", typeof(ScheduleFileSystem) },
        { "print-queue", "printer", typeof(PrinterQueueFileSystem) },
        { "ha", "homeassistant", typeof(HaFileSystem) },
        { "ha-watches", "homeassistant", typeof(HaWatchFileSystem) },
        { "media", "library", typeof(MediaLibraryDiskFileSystem) },
        { "vault", "vault", typeof(TextDiskFileSystem) },
        { "sandbox", "sandbox", typeof(SandboxFileSystem) },
        { "outpost", "outpost", typeof(OutpostFileSystem) },
        { "sugary", "sugary", typeof(SugaryFileSystem) },
        { "sugary-watches", "sugary", typeof(SugaryWatchFileSystem) },
        { "apps", "apps", typeof(AppsFileSystem) },
        { "web", "websearch", typeof(WebFilesFileSystem) }
    };

    // What each mount is expected to advertise, written out rather than derived. Everything else in
    // this file is compared against these, so the registrar's own reflection is never both the code
    // under test and the yardstick — which is what a `registered.ShouldBe(overridden.Count)` was,
    // and it stayed green for a server that had dropped AddFileSystemTools<T>() altogether.
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _advertised =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            // No fs_edit: a timer is immutable, so every branch of an edit could only fail, and an
            // override that can never succeed is the drift declaring-by-overriding removes.
            ["timers"] = ["fs_read", "fs_info", "fs_glob", "fs_search", "fs_create", "fs_delete", "fs_exec"],
            ["schedules"] =
                ["fs_read", "fs_info", "fs_glob", "fs_search", "fs_create", "fs_edit", "fs_move", "fs_delete", "fs_exec"],
            ["print-queue"] =
            [
                "fs_read", "fs_info", "fs_glob", "fs_search", "fs_create", "fs_edit",
                "fs_delete", "fs_copy", "fs_blob_read", "fs_blob_write"
            ],
            // Read and exec over the home, and nothing written: the watches moved to their own mount.
            // The byte read is the rendered file itself, which is what a sandbox command reads: the
            // text read numbers its lines.
            ["ha"] = ["fs_read", "fs_info", "fs_glob", "fs_search", "fs_exec", "fs_blob_read"],
            // The home's watches, at /watchers: a watch is created, edited and deleted as a file, its
            // status read beside it. The byte read serves the rendering, as /ha's does.
            ["ha-watches"] = ["fs_read", "fs_info", "fs_glob", "fs_create", "fs_edit", "fs_delete", "fs_blob_read"],
            // The media library reads only the overlay's status file and writes no text, so it keeps
            // the plain disk surface plus read. It is also the one mount with a move-out rule, and
            // the only one that registers the check.
            ["media"] =
            [
                "fs_read", "fs_info", "fs_glob", "fs_move", "fs_delete", "fs_copy",
                "fs_blob_read", "fs_blob_write", "fs_move_out_check"
            ],
            ["vault"] =
            [
                "fs_read", "fs_info", "fs_glob", "fs_search", "fs_create", "fs_edit", "fs_move",
                "fs_delete", "fs_copy", "fs_blob_read", "fs_blob_write"
            ],
            // Exec is the one thing the sandbox has and the vault does not.
            ["sandbox"] =
            [
                "fs_read", "fs_info", "fs_glob", "fs_search", "fs_create", "fs_edit", "fs_move",
                "fs_delete", "fs_copy", "fs_exec", "fs_blob_read", "fs_blob_write"
            ],
            // The vault's surface plus the move-out check, and no exec. Exec is off unless the
            // operator asked for it, and the row here is a plain outpost. The check is the second
            // mount in the repo to have a rule about what may leave it: a jailed outpost refuses a
            // transfer out of a path it refuses everything else on, and a transfer never reaches
            // fs_move to be refused there.
            ["outpost"] =
            [
                "fs_read", "fs_info", "fs_glob", "fs_search", "fs_create", "fs_edit", "fs_move",
                "fs_delete", "fs_copy", "fs_blob_read", "fs_blob_write", "fs_move_out_check"
            ],
            // Her log, rendered from the database on every read. Nothing that writes: the only way to
            // change it is through Sugary itself.
            ["sugary"] = ["fs_read", "fs_info", "fs_glob", "fs_query", "fs_blob_read"],
            // Glucose watches, at /watchers beside the home's: the home watches' surface, kept in
            // Sugary's store.
            ["sugary-watches"] = ["fs_read", "fs_info", "fs_glob", "fs_create", "fs_edit", "fs_delete", "fs_blob_read"],
            // A person's built apps: a text working tree like the vault's, whose binary build output
            // arrives through the blob write, plus its own exec for the action files.
            ["apps"] =
            [
                "fs_read", "fs_info", "fs_glob", "fs_search", "fs_create", "fs_edit", "fs_move",
                "fs_delete", "fs_copy", "fs_exec", "fs_blob_read", "fs_blob_write"
            ],
            // The browser's files: what a page handed over is read, moved about and copied out, and what
            // a page is to be given arrives through the blob write. Nothing is authored here.
            ["web"] =
            [
                "fs_read", "fs_info", "fs_glob", "fs_move", "fs_delete", "fs_copy", "fs_blob_read", "fs_blob_write"
            ]
        };

    // Which mounts say where they can be written, and where. A workspace is the writable, persistent
    // directory an attachment lands in (ADR 0025), published in the backend's own coordinates; a
    // mount that declares none lands nothing. The sandbox is the only one, and the vault and the
    // media library declare nothing on purpose — a claim nobody reads is one waiting to go stale.
    private static readonly IReadOnlyDictionary<string, string?> _workspaces =
        new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["timers"] = null,
            ["schedules"] = null,
            ["print-queue"] = null,
            ["ha"] = null,
            ["ha-watches"] = null,
            ["media"] = null,
            ["vault"] = null,
            ["sandbox"] = "workspace",
            // The working directory it was started with: where files land and commands run.
            ["outpost"] = "home/someone/project",
            ["sugary"] = null,
            ["sugary-watches"] = null,
            ["apps"] = null,
            ["web"] = null
        };

    // Which mounts accept a person's attachments. The sandbox alone, and deliberately not by way of
    // being the mount that can execute: an outpost is a filesystem on somebody's own machine and may
    // well run commands, so the two claims came apart (ADR 0025, refined). Written out here for the
    // same reason the workspaces are — a claim derived from the code it checks proves nothing.
    private static readonly IReadOnlyDictionary<string, bool> _landingTargets =
        new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["timers"] = false,
            ["schedules"] = false,
            ["print-queue"] = false,
            ["ha"] = false,
            ["ha-watches"] = false,
            ["media"] = false,
            ["vault"] = false,
            ["sandbox"] = true,
            // Never, exec or not. A person's attachments belong in the deployment's own container,
            // not on whichever of their machines happens to be switched on.
            ["outpost"] = false,
            ["sugary"] = false,
            ["sugary-watches"] = false,
            ["apps"] = false,
            // What a person sends lands in the sandbox; a file for a page is copied here when one asks.
            ["web"] = false
        };

    // How far each mount's shell reaches, which is what the exec screen asks before a command runs
    // unasked: a contained shell runs in a container that is part of the deployment, a host shell
    // on somebody's own machine. A separate claim from being able to execute — /ha executes service
    // calls and has no shell at all — and written out for the same reason the others are. The row
    // here is a plain outpost, so null; the executing one is pinned in OutpostExecTests.
    private static readonly IReadOnlyDictionary<string, ShellReach?> _shellReaches =
        new Dictionary<string, ShellReach?>(StringComparer.Ordinal)
        {
            ["timers"] = null,
            ["schedules"] = null,
            ["print-queue"] = null,
            ["ha"] = null,
            ["ha-watches"] = null,
            ["media"] = null,
            ["vault"] = null,
            ["sandbox"] = ShellReach.Contained,
            ["outpost"] = null,
            ["sugary"] = null,
            ["sugary-watches"] = null,
            // Its exec runs a closed catalog of actions, never a shell.
            ["apps"] = null,
            ["web"] = null
        };

    // How each mount's edit lays edits over its files, which a mocked edit is judged by: the disk's (each old text
    // once) for a mount of files, the first occurrence for one whose file renders a record. Written out, as the
    // rest are, so a mount that changes how it edits changes what a check refuses in the same change.
    private static readonly IReadOnlyDictionary<string, TextEditMatching> _editMatchings =
        new Dictionary<string, TextEditMatching>(StringComparer.Ordinal)
        {
            ["timers"] = TextEditMatching.Unique,
            ["schedules"] = TextEditMatching.First,
            ["print-queue"] = TextEditMatching.First,
            ["ha"] = TextEditMatching.Unique,
            ["ha-watches"] = TextEditMatching.First,
            ["media"] = TextEditMatching.Unique,
            ["vault"] = TextEditMatching.Unique,
            ["sandbox"] = TextEditMatching.Unique,
            ["outpost"] = TextEditMatching.Unique,
            ["sugary"] = TextEditMatching.Unique,
            ["sugary-watches"] = TextEditMatching.First,
            ["apps"] = TextEditMatching.Unique,
            ["web"] = TextEditMatching.Unique
        };

    // Where each mount is published, where that is not `/<name>`: an outpost is a separate machine
    // at its own address, and the home's watches share /watchers with every other server's.
    private static string ExpectedMountPoint(string name, FileSystemBackendBase backend) => backend switch
    {
        OutpostFileSystem => $"outpost:{name}",
        HaWatchFileSystem or SugaryWatchFileSystem => "/watchers",
        _ => $"/{name}"
    };

    // Which mounts share their mount point, and how a new entry finds its member. Written out, as
    // the rest are. The home's watches take every watch whose triggers nobody else claims; Sugary's
    // take the glucose kinds.
    private static readonly IReadOnlyDictionary<string, FileSystemUnion?> _unions =
        new Dictionary<string, FileSystemUnion?>(StringComparer.Ordinal)
        {
            ["ha-watches"] = new("/triggers/*/trigger", [], Fallback: true),
            ["sugary-watches"] = new("/triggers/*/trigger", ["glucose", "glucose_trend", "glucose_forecast", "sensor"])
        };

    // The shipped server, not a re-registration of it: each row drives the ConfigModule that runs in
    // production, so a module that never called AddFileSystemTools<T>() or AddFileSystemResource<T>()
    // fails here. Hand-registering the registrar instead — which this test used to do — can only
    // ever assert that the registrar agrees with itself.
    [Theory]
    [MemberData(nameof(Backends))]
    public async Task EveryFilesystemServer_RegistersTheToolsAndTheMountItAdvertises(
        string name, string serverId, Type backendType)
    {
        await using var provider = ConfiguredServer(serverId);

        var registered = provider.GetServices<McpServerTool>()
            .Select(tool => tool.ProtocolTool.Name)
            .Where(FileSystemOperations.ToolNames.Contains)
            .ToList();

        // A tool per operation any of the server's filesystems overrides, and no other.
        registered.ShouldBe(
            ServedBy(serverId).SelectMany(served => _advertised[served]).Distinct(), ignoreOrder: true, serverId);

        var mount = provider.GetServices<McpServerResource>()
            .SingleOrDefault(resource => resource.ProtocolResource?.Uri == $"filesystem://{name}");
        mount.ShouldNotBeNull($"{serverId} must publish its {name} mount");
        mount.ProtocolResource!.Name.ShouldBe(name);
        provider.GetServices<McpServerResource>()
            .Select(resource => resource.ProtocolResource?.Uri)
            .Where(uri => uri?.StartsWith("filesystem://", StringComparison.Ordinal) == true)
            .ShouldBe(ServedBy(serverId).Select(served => $"filesystem://{served}"), ignoreOrder: true, serverId);

        // The shipped backend, so the workspace this pins is the one the server was configured with
        // rather than one a test constructed. The sandbox's comes from its own HomeDir setting: the
        // setting, the declaration and the landing target cannot disagree.
        var configured = (FileSystemBackendBase)provider.GetRequiredService(backendType);
        configured.Workspace.ShouldBe(_workspaces[name], serverId);
        configured.IsLandingTarget.ShouldBe(_landingTargets[name], serverId);
        configured.ShellReach.ShouldBe(_shellReaches[name], serverId);
        var describedMount = Published(FileSystemServerResource.Describe(configured));
        describedMount.Workspace.ShouldBe(_workspaces[name], serverId);
        describedMount.LandingTarget.ShouldBe(_landingTargets[name], serverId);
        McpFileSystemDiscovery.ReadMount(FileSystemServerResource.Describe(configured), new HashSet<string>())!
            .Mount.ShellReach.ShouldBe(_shellReaches[name], serverId);
        McpFileSystemDiscovery.ReadMount(FileSystemServerResource.Describe(configured), new HashSet<string>())!
            .Mount.EditMatching.ShouldBe(_editMatchings[name], serverId);

        // What the server declares with its connection is what its resource publishes, and saying it
        // again says the same: it is worked out once, so nothing in it may change under a running server.
        var declared = provider.GetRequiredService<IOptions<McpServerOptions>>()
            .Value.Capabilities!.Extensions![FileSystemServerResource.Extension];
        ((JsonElement)declared).GetProperty("mounts").EnumerateArray()
            .Select(m => m.GetProperty("name").GetString())
            .ShouldBe(ServedBy(serverId), ignoreOrder: true, serverId);
        ((JsonElement)declared).GetProperty("mounts").EnumerateArray()
            .Single(m => m.GetProperty("name").GetString() == name).GetRawText()
            .ShouldBe(FileSystemServerResource.Describe(configured), serverId);
        FileSystemServerResource.Describe(configured).ShouldBe(FileSystemServerResource.Describe(configured), serverId);

        // Only a shell has a root of its own for the other mounts' links to collide with.
        var occupied = McpFileSystemDiscovery.ReadMount(FileSystemServerResource.Describe(configured), new HashSet<string>())!.Mount.OccupiedNames;
        (occupied is not null).ShouldBe(_shellReaches[name] == ShellReach.Contained, serverId);

        // The backend's own declaration of the same set: what it overrides is what the server
        // registers is what the mount publishes.
        FileSystemServerTools.SupportedToolNames(backendType)
            .ShouldBe(_advertised[name], ignoreOrder: true, serverId);

        // What the filesystem's resource says are its own operations, beside the server's union.
        describedMount.Operations.ShouldBe(_advertised[name], ignoreOrder: true, serverId);

        // What the mount publishes to the model: every operation of its own the model can call, and
        // nothing else — not another filesystem's on the same server. The blob tools and the move-out
        // check are transfer machinery, not model-facing.
        McpFileSystemDiscovery.ReadMount(
                FileSystemServerResource.Describe(configured), McpFileSystemDiscovery.AdvertisedOperations(registered))!
            .Mount.Capabilities.ShouldBe(
                FileSystemOperations.All
                    .Where(o => o.Capability is not null && _advertised[name].Contains(o.ToolName))
                    .Select(o => o.Capability!),
                serverId);
    }

    private static IEnumerable<string> ServedBy(string serverId) =>
        Backends().Select(row => ((string)row[0], (string)row[1])).Where(row => row.Item2 == serverId).Select(row => row.Item1);

    private static ServiceProvider ConfiguredServer(string serverId)
    {
        var services = new ServiceCollection();
        McpServerRegistrations.Get(serverId).Configure(services);
        return services.BuildServiceProvider();
    }

    // Every filesystem backend in the repo, constructed. The tool assertions only need the type,
    // but a mount's identity is a value the instance carries, so the identity assertion holds the
    // real thing — a backend whose FilesystemName drifted from the mount it is published at fails.
    private static IReadOnlyDictionary<string, FileSystemBackendBase> MountedBackends =>
        new Dictionary<string, FileSystemBackendBase>
        {
            ["timers"] = new TimerFileSystem(
                Mock.Of<ITimerStore>(), TimeProvider.System, Mock.Of<IHouseholdVoices>(),
                Mock.Of<IChannelAlerts>()),
            ["schedules"] = new ScheduleFileSystem(
                Mock.Of<IScheduleStore>(), Mock.Of<IAgentCatalog>(), Mock.Of<ICronValidator>(),
                TimeProvider.System),
            ["print-queue"] = new PrinterQueueFileSystem(
                Mock.Of<IPrintSpool>(), Mock.Of<IPrinterClient>(), new PrintQueueGate(), "text,jpeg"),
            ["ha"] = new HaFileSystem(
                new HaCatalogProvider(Mock.Of<IHomeAssistantClient>), Mock.Of<IHomeAssistantClient>),
            ["ha-watches"] = new HaWatchFileSystem(
                new HaCatalogProvider(Mock.Of<IHomeAssistantClient>), Mock.Of<IHomeAssistantClient>),
            ["media"] = new MediaLibraryDiskFileSystem(
                Mock.Of<IFileSystemClient>(), new LibraryPathConfig("/media"),
                new DownloadsOverlay(
                    Mock.Of<IDownloadClient>(), Mock.Of<IDownloadRoutingStore>(),
                    Mock.Of<IFileSystemClient>(), new LibraryPathConfig("/media"))),
            ["vault"] = new TextDiskFileSystem(
                "vault", "A personal vault.", Mock.Of<IFileSystemClient>(),
                new LibraryPathConfig("/vault"), [".md"]),
            ["sandbox"] = new SandboxFileSystem(
                "sandbox", "A sandbox container.", Mock.Of<IFileSystemClient>(),
                new LibraryPathConfig("/sandbox"), Mock.Of<ICommandRunner>(),
                new SandboxDirectories(
                    "/sandbox/home/sandbox_user", "/sandbox/workspace", "/sandbox/workspaces", "/sandbox/tmp", "/sandbox/tmps")),
            ["outpost"] = new OutpostFileSystem(
                "outpost", Mock.Of<IFileSystemClient>(), "/home/someone/project", [".py"]),
            ["sugary"] = new SugaryFileSystem(Mock.Of<ISugaryLog>(), TimeZoneInfo.Utc, Mock.Of<ITableEngine>(), new ReadSnapshots(TimeProvider.System)),
            ["sugary-watches"] = new SugaryWatchFileSystem(
                Mock.Of<IGlucoseWatches>(), Mock.Of<IHouseholdVoices>(), TimeZoneInfo.Utc, TimeProvider.System),
            ["apps"] = AppsMount(),
            ["web"] = new WebFilesFileSystem(new WebFileAreas("/web-files", 1024), Mock.Of<IFileSystemClient>())
        };

    // As its own server registers it: its checks reach most of that server.
    private static AppsFileSystem AppsMount() =>
        global::McpServerApps.Modules.ConfigModule
            .ConfigureApps(new ServiceCollection().AddLogging(), new AppsSettings { AppsDomain = "apps.test" })
            .BuildServiceProvider()
            .GetRequiredService<AppsFileSystem>();

    // The other half of the same idea. A mount's identity used to be written three times per server
    // — in the backend, in the resource address, and in the resource body's name and mount point —
    // and nothing compared the three. Now all three come off the backend's one name, so a mount the
    // agent discovered at an address is a mount it can address.
    [Theory]
    [MemberData(nameof(Backends))]
    public void EveryFilesystemServer_PublishesItsMountAtTheAddressDerivedFromItsName(
        string name, string serverId, Type backendType)
    {
        var backend = MountedBackends[name];
        backend.ShouldBeOfType(backendType);

        var services = new ServiceCollection();
        typeof(FileSystemServerResource)
            .GetMethod(nameof(FileSystemServerResource.AddFileSystemResource))!
            .MakeGenericMethod(backendType)
            .Invoke(null, [services.AddMcpServer()]);

        services.Single(d => d.ServiceType == typeof(McpServerResource))
            .Lifetime.ShouldBe(ServiceLifetime.Singleton, name);

        backend.FilesystemName.ShouldBe(name, serverId);
        FileSystemServerResource.Address(backend.FilesystemName).ShouldBe($"filesystem://{name}");

        var published = Published(FileSystemServerResource.Describe(backend));
        published.Name.ShouldBe(name);
        // An outpost is a separate machine, so its name is a machine address rather than a branch
        // of the one tree every other mount shares.
        published.MountPoint.ShouldBe(ExpectedMountPoint(name, backend));
        published.Description.ShouldBe(backend.DescribeMount);

        // The union as published and as the agent reads it back: a member alone at its mount point
        // (the home's watches before any other server's join them) is mounted there all the same.
        var expectedUnion = _unions.GetValueOrDefault(name);
        published.Union?.RouteBy.ShouldBe(expectedUnion?.RouteBy, name);
        published.Union?.Claims.ShouldBe(expectedUnion?.Claims ?? [], name);
        published.Union?.Fallback.ShouldBe(expectedUnion?.Fallback ?? false, name);
        (published.Union is null).ShouldBe(expectedUnion is null, name);
        var discovered = McpFileSystemDiscovery.ReadMount(FileSystemServerResource.Describe(backend), new HashSet<string>())!.Mount;
        discovered.MountPoint.ShouldBe(ExpectedMountPoint(name, backend), name);
        (discovered.Union?.RouteBy, discovered.Union?.Fallback).ShouldBe((expectedUnion?.RouteBy, expectedUnion?.Fallback), name);
        (discovered.Union?.Claims ?? []).ShouldBe(expectedUnion?.Claims ?? [], name);
        published.Description.ShouldNotBeNullOrWhiteSpace(name);
    }

    // The only prompt asserted anywhere in the codebase, and it earns that here because the prompt
    // has stopped being a constant: it is built from the mount point and the workspace the server
    // was configured with, so renaming the filesystem or moving the workspace changes it with no
    // other edit. The mount-point guard the image alias test adds pins the alias to the mount, not
    // to this prose, so a literal in here would go quietly wrong instead.
    [Fact]
    public void TheSandboxPrompt_NamesTheMountPointAndWorkspaceItWasGiven()
    {
        var built = SandboxPrompt.Build("/box", "work", "home/someone");

        built.ShouldContain("`/box/work`");
        built.ShouldContain("`/box/home/someone`");
        built.ShouldNotContain("/sandbox");
        built.ShouldNotContain("sandbox_user");
    }

    // The skill body moved out of the prompt and took the layout with it, so it is built from the
    // same two values and held to the same rule.
    [Fact]
    public void TheSandboxSkill_NamesTheMountPointAndWorkspaceItWasGiven()
    {
        var built = SandboxSkill.Body("/box", "work", "home/someone");

        built.ShouldContain("`/box/work`");
        built.ShouldContain("`/box/home/someone`");
        built.ShouldContain("`/work/x`");
        built.ShouldContain("/box/etc");
        built.ShouldNotContain("/sandbox");
        built.ShouldNotContain("sandbox_user");
    }

    [Fact]
    public void TheSandboxServer_BuildsItsPromptFromTheMountItPublishes()
    {
        using var provider = ConfiguredServer("sandbox");
        var backend = provider.GetRequiredService<SandboxFileSystem>();

        var prompt = new McpSystemPrompt(
            backend, provider.GetRequiredService<McpServerSandbox.Settings.McpSettings>()).GetSandboxPrompt();

        prompt.ShouldContain($"{backend.MountPoint}/{backend.Workspace}");
        prompt.ShouldContain($"{backend.MountPoint}/{backend.Shared}");
    }

    // The prompt and the skill promise the other mounts only where a command will find them: a
    // sandbox with both a launcher and a bridge.
    [Fact]
    public void TheSandboxsProse_SpeaksOfTheOtherMountsOnlyWhereItServesThem()
    {
        SandboxPrompt.Build("/box", "work", "home/someone", servesMounts: true).ShouldContain("other mounts as directories");
        SandboxPrompt.Build("/box", "work", "home/someone").ShouldNotContain("other mounts");
        SandboxSkill.Body("/box", "work", "home/someone", servesMounts: true).ShouldContain("vfsChanges");
        SandboxSkill.Body("/box", "work", "home/someone").ShouldNotContain("vfsChanges");
    }

    // That the resource the registrar really builds carries the same three, so nothing between the
    // backend and the wire re-derives them.
    [Fact]
    public void TheRegisteredResource_TakesItsAddressAndBodyFromTheBackend()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new PickyBackend());
        services.AddMcpServer().AddFileSystemResource<PickyBackend>();
        using var provider = services.BuildServiceProvider();

        var resource = provider.GetServices<McpServerResource>().Single();

        resource.ProtocolResource!.Uri.ShouldBe("filesystem://picky");
        resource.ProtocolResource.Name.ShouldBe("picky");
        resource.ProtocolResource.Description.ShouldBe(new PickyBackend().DescribeMount);
        resource.ProtocolResource.MimeType.ShouldBe("application/json");

    }

    // Read back the way McpFileSystemDiscovery reads it, so the body this test approves is the body
    // the agent's mount actually parses.
    private static PublishedMount Published(string json) =>
        JsonSerializer.Deserialize<PublishedMount>(
            json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private record PublishedMount(
        string Name, string MountPoint, string Description, string? Workspace, bool LandingTarget,
        IReadOnlyList<string>? Operations, PublishedUnion? Union);

    private record PublishedUnion(string RouteBy, IReadOnlyList<string> Claims, bool Fallback);

    // The move-out check inverts what an override means: elsewhere overriding declares "I can do
    // this", here it declares "I have something to refuse". So a backend with no rule registers no
    // tool, and the base default answers every path as allowed — which is why adding the check
    // touched no other backend.
    [Fact]
    public async Task ABackendWithNoMoveOutRule_RegistersNoCheckAndAllowsEveryPath()
    {
        FileSystemServerTools.SupportedToolNames(typeof(PickyBackend))
            .ShouldNotContain("fs_move_out_check");

        (await new PickyBackend().MoveOutCheckAsync("anything", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsMoveOutCheckResult>.Ok>();
    }

    // The other half: the media library has a rule, so it registers the tool with its own prose.
    [Fact]
    public void TheOneBackendWithAMoveOutRule_RegistersTheCheckWithItsOwnDescription()
    {
        var backend = MountedBackends["media"];

        FileSystemServerTools.SupportedToolNames(typeof(MediaLibraryDiskFileSystem))
            .ShouldContain("fs_move_out_check");
        backend.DescribeMoveOutCheck.ShouldNotBe(new PickyBackend().DescribeMoveOutCheck);
    }

    [Fact]
    public void RegisteredTools_CarryTheBackendsDescriptions()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new PickyBackend());
        services.AddMcpServer().AddFileSystemTools<PickyBackend>();
        using var provider = services.BuildServiceProvider();

        var tools = provider.GetServices<McpServerTool>().ToList();

        tools.Select(t => t.ProtocolTool.Name).ShouldBe(["fs_read"]);
        tools.Single().ProtocolTool.Description.ShouldBe(new PickyBackend().DescribeRead);
    }

    // The two blob operations have two shapes — the chunk stream the transfer machinery drives and
    // the ranged pair the wire carries — and the base invites a backend with real random access to
    // override the ranged pair beside, or instead of, the streamed one. Capability was keyed on the
    // chunk methods alone, so such a backend advertised no fs_blob_read at all while the registrar
    // dispatched fs_blob_read to exactly the method it had overridden.
    [Fact]
    public void ABackendThatOverridesOnlyTheRangedBlobPair_StillAdvertisesTheBlobTools()
    {
        FileSystemServerTools.SupportedToolNames(typeof(RangedBlobBackend))
            .ShouldBe(["fs_blob_read", "fs_blob_write"], ignoreOrder: true);
    }

    // The other direction, and the one that could ship a lie: the wire dispatches fs_blob_write to
    // the ranged method, and the streamed default underneath it refuses every nonzero offset while
    // the transfer driver sends one per 256 KiB chunk. So a backend that only streams bytes serves
    // reads fine — the read default replays the stream — and advertises no ranged write at all,
    // rather than one that works only for files smaller than a single chunk.
    [Fact]
    public void ABackendThatOnlyStreamsBytes_AdvertisesTheBlobReadItCanServeAndNoBlobWrite()
    {
        FileSystemServerTools.SupportedToolNames(typeof(StreamingBlobBackend)).ShouldBe(["fs_blob_read"]);
    }

    private sealed class StreamingBlobBackend : FileSystemBackendBase
    {
        public override string FilesystemName => "streamed";

        public override string DescribeMount => "Bytes, forward-only.";

        public override async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksAsync(
            string path, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield return new byte[] { 1, 2, 3 };
        }

        public override Task<long> WriteChunksAsync(string path, IAsyncEnumerable<ReadOnlyMemory<byte>> chunks,
            bool overwrite, bool createDirectories, CancellationToken ct) =>
            Task.FromResult(0L);
    }

    private sealed class RangedBlobBackend : FileSystemBackendBase
    {
        public override string FilesystemName => "ranged";

        public override string DescribeMount => "Bytes, addressed by range.";

        public override Task<FsResult<FsBlobReadResult>> ReadBlobAsync(
            string path, long offset, int length, CancellationToken ct) =>
            Task.FromResult<FsResult<FsBlobReadResult>>(new FsResult<FsBlobReadResult>.Ok(
                new FsBlobReadResult { ContentBase64 = "", Eof = true, TotalBytes = 0 }));

        public override Task<FsResult<FsBlobWriteResult>> WriteBlobAsync(
            string path, string contentBase64, long offset, bool overwrite, bool createDirectories,
            CancellationToken ct) =>
            Task.FromResult<FsResult<FsBlobWriteResult>>(new FsResult<FsBlobWriteResult>.Ok(
                new FsBlobWriteResult { Path = path, BytesWritten = 0, TotalBytes = 0 }));
    }

    private sealed class PickyBackend : FileSystemBackendBase
    {
        public override string FilesystemName => "picky";

        public override string DescribeRead => "Reads only the one file this mount is willing to serve.";

        public override string DescribeMount => "One file, and only if you ask nicely.";

        public override Task<FsResult<FsReadResult>> ReadAsync(string path, int? offset, int? limit, CancellationToken ct) =>
            Task.FromResult(path == "allowed.md"
                ? new FsResult<FsReadResult>.Ok(new FsReadResult
                {
                    FilePath = path, Content = "", TotalLines = 0, Truncated = false
                })
                : NotFound<FsReadResult>(path));
    }
}