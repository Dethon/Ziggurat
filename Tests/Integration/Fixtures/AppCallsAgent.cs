using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Alerts;
using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Household;
using Domain.DTOs.Voice;
using Domain.Security;
using Domain.Tools.Config;
using Domain.Tools.Files;
using Domain.Tools.FileSystem.Bridge;
using Domain.Tools.Timers.Vfs;
using global::Agent.App;
using Infrastructure.Agents;
using Infrastructure.Clients;
using Infrastructure.Extensions;
using Infrastructure.Timers;
using Infrastructure.Utils;
using Mcp.Hosting;
using McpServerTimers.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Tests.Integration.McpServers;

namespace Tests.Integration.Fixtures;

// The agent's app read route, hosted alone on a port of its own as the agent maps it, over households
// a test writes and servers it starts in process: what the apps server forwards a built app's reads to.
public sealed class AppCallsAgent : IAsyncDisposable
{
    // Where the deployment runs the apps server, whose credential (the suite's) is the one a read must
    // present.
    public const string AppsServer = TestCheckCalls.AppsServer;

    private readonly WebApplication _app;
    private readonly HttpClient _client = new();

    private AppCallsAgent(WebApplication app, int port, AgentHouseholds households)
    {
        _app = app;
        Address = $"http://localhost:{port}";
        Households = households;
    }

    public string Address { get; }

    public AgentHouseholds Households { get; }

    public ViewerRegistryCache Registries => _app.Services.GetRequiredService<ViewerRegistryCache>();

    public static async Task<AppCallsAgent> StartAsync(
        AgentHouseholds households,
        SharedServers? shared = null,
        IReadOnlyDictionary<string, string>? online = null,
        long maxFileBytes = 64 * 1024 * 1024,
        TimeProvider? clock = null)
    {
        shared = (shared ?? new SharedServers()) with { Apps = AppsServer };
        var definitions = new AgentDefinitionProvider(new HouseholdAgentSource(households, shared), new CustomAgentRegistry());
        var (port, app) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
            builder.Services
                .AddSingleton(TestAssertions.Verifier(clock))
                .AddSingleton(TestCheckCalls.Verifier())
                .AddSingleton(McpTestSecret.Credentials)
                .AddSingleton(shared)
                .AddSingleton<IAgentDefinitionProvider>(definitions)
                .AddSingleton<IAccountStanding>(new HouseholdAccountStanding(households))
                .AddSingleton(new ViewerRegistries(
                    definitions, McpTestSecret.Credentials, TimeProvider.System,
                    new InProcessOwnServers(online ?? new Dictionary<string, string>()), McpTestSecret.CallTokens))
                .AddAppCalls(new VfsBridgeSettings { MaxFileBytes = maxFileBytes }, new AppCallSettings());
            var built = builder.Build();
            built.MapAppCalls();
            return built;
        });
        return new AppCallsAgent(app, port, households);
    }

    // A read or write as the apps server forwards it: its own credential and the viewer's `apps` assertion, or a
    // check's call token in its place.
    public Task<HttpResponseMessage> CallAsync(
        string operation, AppCallScope app, JsonObject arguments, string? assertion,
        string? credential = McpTestSecret.Value, IReadOnlyDictionary<string, string>? headers = null, string? callToken = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Address + AppCalls.AgentRoute(operation))
        {
            Content = JsonContent.Create(new AppCallRequest { App = app, Arguments = arguments })
        };
        if (credential is not null)
        {
            request.Headers.Add("Authorization", SharedSecret.Header(credential));
        }

        if (assertion is not null)
        {
            request.Headers.Add(ForwardedAccount.AssertionHeader, assertion);
        }

        if (callToken is not null)
        {
            request.Headers.Add(AppCalls.CheckCallTokenHeader, callToken);
        }

        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            request.Headers.Add(name, value);
        }

        return _client.SendAsync(request);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

// A household's text filesystem, published as `/<name>` by a server of its own, its files on a disk the
// test writes: text read, search, glob, info and the blob read a copy streams through.
public sealed class TextFileServer : IAsyncDisposable
{
    private readonly RunningServer _server;

    private TextFileServer(RunningServer server, string directory)
    {
        _server = server;
        Directory = directory;
    }

    public string Directory { get; }

    public string Endpoint => _server.Endpoint;

    // `shell`: the mount is a shell's own disk, as the sandbox is, which a bridged call never serves.
    public static async Task<TextFileServer> StartAsync(string name, IReadOnlyDictionary<string, string> files, bool shell = false)
    {
        var directory = ServerDirectory.New("app-calls");
        foreach (var (path, content) in files)
        {
            var full = Path.Combine(directory, path);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, content);
        }

        System.IO.Directory.CreateDirectory(directory);
        string[] extensions = [".md", ".txt", ".json", ".png"];
        var server = await InMemoryMcpServer.StartAsync(services =>
        {
            services.AddTransient<IFileSystemClient, LocalFileSystemClient>();
            if (shell)
            {
                services
                    .AddSingleton(sp => new ShellDisk(name, sp.GetRequiredService<IFileSystemClient>(), new LibraryPathConfig(directory), extensions))
                    .AddToolServer(new TextServerSettings(), ToolResponse.Create)
                    .AddFileSystemTools<ShellDisk>()
                    .AddFileSystemResource<ShellDisk>();
                return;
            }

            services
                .AddSingleton(sp => new TextDiskFileSystem(
                    name, $"The household's {name}.", sp.GetRequiredService<IFileSystemClient>(), new LibraryPathConfig(directory), extensions, Arriving.Aside))
                .AddToolServer(new TextServerSettings(), ToolResponse.Create)
                .AddFileSystemTools<TextDiskFileSystem>()
                .AddFileSystemResource<TextDiskFileSystem>();
        });
        return new TextFileServer(server, directory);
    }

    private sealed class ShellDisk(string name, IFileSystemClient client, LibraryPathConfig root, string[] extensions)
        : TextDiskFileSystem(name, $"A shell's own {name}.", client, root, extensions, Arriving.Aside)
    {
        public override ShellReach? ShellReach => global::Domain.DTOs.ShellReach.Contained;
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        System.IO.Directory.Delete(Directory, recursive: true);
    }

    private sealed record TextServerSettings : IMcpHostSettings
    {
        public McpGateSettings Mcp => McpTestSecret.Gate;
    }
}

// A household's home, published as `/ha` by a server of its own: each entity's actions `turn_on`, `turn_off`,
// `lock` and `unlock`, each run remembered with who ran it, on which channel, where and with which words.
// Anything else is no action of the entity's (exit 127), as a mount's closed catalog answers one. Its info
// answers as the home's does: an entity (a name with a dot) a directory, a catalog name an action file under
// it or at the mount's root, nothing else there.
public sealed class HomeActionsServer : IAsyncDisposable
{
    private readonly RunningServer _server;
    private readonly ConcurrentQueue<string> _ran;

    private HomeActionsServer(RunningServer server, ConcurrentQueue<string> ran)
    {
        _server = server;
        _ran = ran;
    }

    public string Endpoint => _server.Endpoint;

    // `<person> on <channel>: <entity> <command line>`, in the order they ran.
    public IReadOnlyList<string> Ran => [.. _ran];

    public static async Task<HomeActionsServer> StartAsync()
    {
        var ran = new ConcurrentQueue<string>();
        var server = await InMemoryMcpServer.StartAsync(services => services
            .AddSingleton(new HomeMount(ran))
            .AddToolServer(new HomeServerSettings())
            .AddFileSystemTools<HomeMount>()
            .AddFileSystemResource<HomeMount>());
        return new HomeActionsServer(server, ran);
    }

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    private sealed record HomeServerSettings : IMcpHostSettings
    {
        public McpGateSettings Mcp => McpTestSecret.Gate;
    }

    private sealed class HomeMount(ConcurrentQueue<string> ran, FileSystemCaller? caller = null) : FileSystemBackendBase
    {
        private static readonly string[] _catalog = ["turn_on", "turn_off", "lock", "unlock"];

        public override string FilesystemName => "ha";

        public override string DescribeMount => "The home's entities.";

        public override FileSystemBackendBase For(FileSystemCaller caller) => new HomeMount(ran, caller);

        public override Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct)
        {
            var segments = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            var entity = segments.Length == 0 || segments is [var only] && only.Contains('.');
            var action = segments is [var atRoot] && _catalog.Contains(atRoot)
                         || segments is [var named, var last] && named.Contains('.') && _catalog.Contains(last);
            return Task.FromResult<FsResult<FsInfoResult>>(new FsResult<FsInfoResult>.Ok(new FsInfoResult
            {
                Exists = entity || action,
                Path = path,
                IsDirectory = entity ? true : action ? false : null,
                Executable = action
            }));
        }

        public override Task<FsResult<FsExecResult>> ExecAsync(string path, string command, int? timeoutSeconds, CancellationToken ct)
        {
            var action = WithoutDotSlash(command.Split(' ')[0]);
            var known = _catalog.Contains(action);
            if (known)
            {
                var identity = caller?.Conversation?.Identity;
                ran.Enqueue($"{identity?.Subject} on {identity?.ChannelId}: {path} {command}");
            }

            return Task.FromResult<FsResult<FsExecResult>>(new FsResult<FsExecResult>.Ok(new FsExecResult
            {
                Stdout = known ? $"{path}: {action}\n" : "",
                Stderr = known ? "" : $"{action}: no such action on {path}\n",
                ExitCode = known ? 0 : 127,
                Truncated = false,
                TimedOut = false,
                DurationMs = 1,
                Cwd = path
            }));
        }
    }
}

// A household's countdown timers, published as `/timers` by a server of its own as the timers server
// publishes them (TimerFileSystem over its in-memory store, the households' zones read as the accounts
// service answers them), and rung by its own fire loop on a clock the test drives: a timer with no target
// rings on its owner's channels, one naming a satellite on its household's voice server, each ring
// remembered.
public sealed class TimersServer : IAsyncDisposable
{
    // TimerFireService's own poll cadence.
    private static readonly TimeSpan _poll = TimeSpan.FromSeconds(1);

    private readonly RunningServer _server;
    private readonly TimerFireService _ringing;
    private readonly ArmedClock _clock;
    private readonly RingingChannels _channels;
    private readonly KitchenSatellites _satellites;

    private TimersServer(
        RunningServer server, TimerFireService ringing, ArmedClock clock, RingingChannels channels, KitchenSatellites satellites)
    {
        _server = server;
        _ringing = ringing;
        _clock = clock;
        _channels = channels;
        _satellites = satellites;
    }

    public string Endpoint => _server.Endpoint;

    // Each ring on its people's channels, in the order they rang.
    public IReadOnlyList<ChannelAlertNotification> Rung => _channels.Rung;

    // Each ring on a satellite, with the household whose voice server it was sent to, in the order they rang.
    public IReadOnlyList<(string Household, AnnounceRequest Ring)> RungOnSatellites => _satellites.Rung;

    public static async Task<TimersServer> StartAsync(IHouseholdConfiguration households)
    {
        var clock = new ArmedClock();
        var store = new InMemoryTimerStore();
        var channels = new RingingChannels();
        var satellites = new KitchenSatellites();
        var server = await InMemoryMcpServer.StartAsync(services => services
            .AddSingleton(households)
            .AddSingleton(new TimerFileSystem(store, clock, satellites, channels))
            .AddToolServer(new TimersServerSettings())
            .AddFileSystemTools<TimerFileSystem>()
            .AddFileSystemResource<TimerFileSystem>());
        var ringing = new TimerFireService(
            store, new AlertRinger(satellites, channels, clock, NullLogger<AlertRinger>.Instance), clock, NullLogger<TimerFireService>.Instance);
        await ringing.StartAsync(CancellationToken.None);
        return new TimersServer(server, ringing, clock, channels, satellites);
    }

    // The clock moved a poll at a time until something rings, on an owner's channels or on a satellite.
    public async Task AdvanceUntilRungAsync()
    {
        await _clock.WaitForLiveAsync(_poll);
        await Eventually.Until(() =>
        {
            var rung = _channels.Rung.Count + _satellites.Rung.Count > 0;
            if (!rung)
            {
                _clock.Advance(_poll);
            }

            return rung;
        }, "a timer to ring");
    }

    public async ValueTask DisposeAsync()
    {
        await _ringing.StopAsync(CancellationToken.None);
        _ringing.Dispose();
        await _server.DisposeAsync();
    }

    private sealed record TimersServerSettings : IMcpHostSettings
    {
        public McpGateSettings Mcp => McpTestSecret.Gate;
    }

    private sealed class RingingChannels : IChannelAlerts
    {
        private readonly ConcurrentQueue<ChannelAlertNotification> _rung = new();

        public IReadOnlyList<ChannelAlertNotification> Rung => [.. _rung];

        public Task<bool> RingAsync(ChannelAlertNotification alert, bool held, CancellationToken ct)
        {
            _rung.Enqueue(alert);
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<DismissedAlert>> StopAllAsync(string tenantId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DismissedAlert>>([]);
    }

    // Every household's voice server, as the relay reaches it by naming the household: one satellite,
    // `kitchen-01` in the Kitchen, taking every ring it is sent.
    private sealed class KitchenSatellites : IHouseholdVoices
    {
        private readonly ConcurrentQueue<(string Household, AnnounceRequest Ring)> _rung = new();

        public IReadOnlyList<(string Household, AnnounceRequest Ring)> Rung => [.. _rung];

        public HouseholdVoice For(string tenantId) =>
            new(new Announcer(tenantId, _rung), new NothingRinging(), new Roster());

        private sealed class Announcer(string household, ConcurrentQueue<(string, AnnounceRequest)> rung) : IInsistentAnnouncer
        {
            public Task<AnnounceResponse> StartAsync(AnnounceRequest request, CancellationToken ct)
            {
                rung.Enqueue((household, request));
                return Task.FromResult(new AnnounceResponse
                {
                    AnnouncementId = $"ring-{rung.Count}",
                    Satellites = [new AnnouncementOutcome { Id = "kitchen-01", Status = AnnouncementOutcome.Started }]
                });
            }
        }

        private sealed class NothingRinging : IAlertDismisser
        {
            public Task<IReadOnlyList<DismissedAlert>> DismissAllAsync(CancellationToken ct) =>
                Task.FromResult<IReadOnlyList<DismissedAlert>>([]);
        }

        private sealed class Roster : ISatelliteCatalog
        {
            public Task<IReadOnlyList<SatelliteDescriptor>> GetAllAsync(CancellationToken ct) =>
                Task.FromResult<IReadOnlyList<SatelliteDescriptor>>([new("kitchen-01", "Kitchen")]);

            public Task<IReadOnlyList<string>> ResolveAsync(AnnounceTarget target, CancellationToken ct) =>
                Task.FromResult<IReadOnlyList<string>>(
                    target.SatelliteId == "kitchen-01" || target.SatelliteIds?.Contains("kitchen-01") == true
                    || string.Equals(target.Room, "Kitchen", StringComparison.OrdinalIgnoreCase) || target.All == true
                        ? ["kitchen-01"]
                        : []);
        }
    }
}

// The households' configuration as the accounts service would answer the agent, each written by the test.
public sealed class AgentHouseholds : IHouseholdConfiguration
{
    private readonly Dictionary<string, AgentHouseholdConfig> _households = [];

    public void Add(
        string id, params AgentDefinition[] agents) => Add(id, agents, null);

    public void Add(
        string id, IReadOnlyList<AgentDefinition> agents, FeaturesSection? features,
        IReadOnlyList<string>? ownServers = null, bool suspended = false, IReadOnlyList<string>? disabled = null) =>
        _households[id] = new AgentHouseholdConfig(
            id, false, new HouseholdSettings { Name = "Casa", TimeZone = "UTC" },
            new AgentsSection { Agents = [.. agents.Select(d => new HouseholdAgent { Id = d.Id, Definition = d })] },
            features ?? new FeaturesSection(), new SpacesSection(), "household-key",
            DisabledPeople: disabled, Suspended: suspended, OwnServers: ownServers);

    public void Change(string id, Func<AgentHouseholdConfig, AgentHouseholdConfig> change) =>
        _households[id] = change(_households[id]);

    // The accounts service not answering: every household's configuration is an outage.
    public bool Unreadable { get; set; }

    public Task<AgentHouseholdConfig> ForAgentAsync(string householdId, CancellationToken ct) =>
        Unreadable
            ? Task.FromException<AgentHouseholdConfig>(AccountsAway.Failure())
            : Task.FromResult(_households[householdId]);

    public Task<HouseholdSettings> SettingsAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        Unreadable
            ? Task.FromException<HouseholdSettings>(AccountsAway.Failure())
            : Task.FromResult(_households[householdId].Settings);

    public Task<IdealistaKeys?> IdealistaKeysAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<SpacesSection> SpacesAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<AppAsksSection> AppAsksAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<AppsFeature> AppsFeatureAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<HouseholdTelegramBot>> TelegramBotsAsync(CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<HouseholdAgentNames> AgentNamesAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<HouseholdMembers>> PeopleAsync(CancellationToken ct) =>
        throw new NotSupportedException();
}