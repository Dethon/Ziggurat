using System.Collections.Concurrent;
using Accounts.Store;
using Agent.App;
using Domain.DTOs;
using Domain.DTOs.Household;
using Domain.DTOs.WebChat;
using Domain.Security.Sealing;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Microsoft.AspNetCore.Builder;
using Tests.Integration.Fixtures;

namespace Tests.E2E.Fixtures;

// The containers behind every WebChat E2E collection, owned process-wide rather than per fixture:
// collections run at once only if they share one stack, so the build and the start are memoized
// (whoever asks first) and the containers refcounted, torn down when the last collection lets go.
// Collections stay apart by the account a test signs in as and the space its pages live in, each
// reserving a slice of both.
//   WebChatStack.cs              lifecycle, slices, the home household's agents and spaces
//   WebChatStack.Containers.cs   starting the containers, wired as compose wires them
//   WebChatStack.Seeding.cs      the accounts store made in this process before the service starts
//   WebChatStack.People.cs       a test's people and sessions, and the accounts service's commands
//   WebChatStack.Dictation.cs    the stubbed whisper
//   WebChatStack.Diagnostics.cs  logs, Redis, and why a start never finished
internal sealed partial class WebChatStack
{
    private const string AgentKeysUrl = $"http://agent:8080{AgentKeysApi.Path}";

    // CALLERS__agent: the agent API's own secret, as compose hands it.
    private const string AgentCredential = "e2e-agent-api-secret";

    private static readonly Lock _gate = new();
    private static Task? _images;
    private static Task<WebChatStack>? _started;
    private static int _refCount;

    private INetwork? _network;
    private IContainer? _redis;
    private IContainer? _mcpVault;
    private IContainer? _mcpChannelSignalR;
    private IContainer? _agent;
    private IContainer? _webui;
    private IContainer? _caddy;
    private IContainer? _mcpSugary;
    private IContainer? _accounts;
    private IContainer? _mcpApps;
    private WebApplication? _whisper;
    private FakeKeyProviders? _keyProviders;
    private FakeOpenRouter? _model;
    private int _caddyPort;

    private int _sliceIndex = -1;

    // Each collection takes a space: the sidebar's topics are scoped by agent and space, not by user,
    // so per-collection users alone let one suite tap another's renamed topic. They must be spaces of
    // the household's configuration, or the client opens the household's first space instead.
    private static readonly string[] _spaces =
        ["alpha", "bravo", "charlie", "delta", "echo", "foxtrot", "golf", "hotel", "india", "juliett", "lima", "mike", "november", "oscar", "papa", "quebec", "romeo", "sierra", "tango", "uniform", "victor", "whiskey", "xray", "yankee", "zulu"];

    // A space no collection works in, with a name, colour and agent of its own.
    public static readonly HouseholdSpace Kitchen = new()
    {
        Slug = "kilo", Name = "Kilo Kitchen", AccentColor = "#2a9d8f", DefaultAgent = "vision-agent", Order = 99
    };

    // A block is sized past the number of tests in its collection so no user is handed out twice: a
    // page opening as a user with topics can be handed a pending approval's full-viewport modal. Raise
    // these when a collection grows past its block rather than letting the counter wrap.
    public const int UsersPerCollection = 24;
    public const int CollectionSlices = 25;

    public string WebChatUrl { get; private set; } = "";

    // Straight from the Sugary server, not through Caddy, so a test sends the session check's headers
    // for the account it acts as (AccountForAsync) as the proxy would.
    public string SugaryUrl { get; private set; } = "";

    public string SugaryMcpEndpoint { get; private set; } = "";

    // So a test builds an app and the data it reads as the agent would, with no model turn.
    public string AppsMcpEndpoint { get; private set; } = "";
    public string VaultMcpEndpoint { get; private set; } = "";

    // Under localhost, so an app origin is a secure context in Chromium. Its Caddy site answers https at
    // AppsPort, reached by a host-resolver rule (an app's link names no port).
    public const string AppsDomain = "apps.localhost";
    public int AppsPort { get; private set; }

    // The second household's agent whose vault reads run unasked, as a built app's reads must
    // (`.claude/rules/apps.md`, "The app call API"); not the home's, whose picker every collection reads.
    public const string AppReaderAgent = "app-reader";

    // The chat E2E's reply cap rather than the shipped two minutes, so a turn slowed by a loaded
    // machine fails as the agent's, not as the phone's timeout.
    public static TimeSpan SugaryTurnTimeout { get; } = TimeSpan.FromMinutes(3);

    // What the stubbed whisper answers, kept per space so dictation collections can run at once.
    private readonly Dictionary<string, string> _transcripts = [];
    private readonly Dictionary<string, int> _statuses = [];
    private readonly Dictionary<string, byte[]> _lastAudio = [];
    private readonly Lock _stub = new();

    private const string DefaultTranscript = "hola desde el micrófono";

    // The key households' secrets are sealed under, made for this stack.
    private static readonly string _masterKey = Convert.ToBase64String(SealingKey.Generate().Export());
    private readonly ConcurrentDictionary<(bool Elsewhere, Role Role), ConcurrentQueue<Seeded>> _pool = new();
    private Seeded? _probe;

    private readonly ConcurrentDictionary<int, Lazy<Task<Seeded>>> _sessions = new();

    // One command at a time, as they write one SQLite file.
    private readonly SemaphoreSlim _seeding = new(1, 1);

    public (int UserBlock, string Space) ReserveSlice()
    {
        var slice = (int)((uint)Interlocked.Increment(ref _sliceIndex) % CollectionSlices);
        return (slice * UsersPerCollection, _spaces[slice]);
    }

    public static string NameOf(int userIndex) => $"TestUser-{userIndex}";

    // Memoized apart from the start so each keeps the caller's own budget: a build is allowed twenty
    // minutes and a start five.
    public static Task EnsureImagesAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            return _images ??= BuildImagesAsync(ct);
        }
    }

    public static async Task<WebChatStack> AcquireAsync(CancellationToken ct)
    {
        Task<WebChatStack> started;
        lock (_gate)
        {
            started = _started ??= StartAsync(ct);
            _refCount++;
        }

        return await started;
    }

    public static async Task ReleaseAsync()
    {
        WebChatStack? stack = null;
        Task<WebChatStack>? started;
        lock (_gate)
        {
            if (--_refCount > 0)
            {
                return;
            }

            started = _started;
            _started = null;
            _images = null;
        }

        if (started is not null)
        {
            try
            {
                stack = await started;
            }
            catch
            {
                // The failure already reached whoever awaited the acquire.
            }
        }

        if (stack is not null)
        {
            await stack.StopAsync();
        }
    }

    private static async Task BuildImagesAsync(CancellationToken ct)
    {
        var solutionRoot = TestHelpers.FindSolutionRoot();

        // Distinct images build side by side, once the base they share is there.
        await Task.WhenAll(
            CheckoutImages.EnsureAsync(solutionRoot, E2EImages.McpVault, ct),
            CheckoutImages.EnsureAsync(solutionRoot, E2EImages.ChannelSignalR, ct),
            CheckoutImages.EnsureAsync(solutionRoot, E2EImages.Agent, ct),
            CheckoutImages.EnsureAsync(solutionRoot, E2EImages.WebUi, ct),
            CheckoutImages.EnsureAsync(solutionRoot, E2EImages.McpSugary, ct),
            CheckoutImages.EnsureAsync(solutionRoot, E2EImages.McpApps, ct),
            CheckoutImages.EnsureAsync(solutionRoot, E2EImages.Accounts, ct));
    }

    private static async Task<WebChatStack> StartAsync(CancellationToken ct)
    {
        var stack = new WebChatStack();
        await stack.StartContainersAsync(ct);
        return stack;
    }

    // Torn down together, as every second of this is wall clock after the last test; only the network
    // has to outlive what is attached to it.
    private async Task StopAsync()
    {
        await Task.WhenAll(
            _whisper is null ? Task.CompletedTask : _whisper.DisposeAsync().AsTask(),
            _keyProviders is null ? Task.CompletedTask : _keyProviders.DisposeAsync().AsTask(),
            _model is null ? Task.CompletedTask : _model.DisposeAsync().AsTask(),
            _caddy is null ? Task.CompletedTask : _caddy.DisposeAsync().AsTask(),
            _mcpSugary is null ? Task.CompletedTask : _mcpSugary.DisposeAsync().AsTask(),
            _mcpApps is null ? Task.CompletedTask : _mcpApps.DisposeAsync().AsTask(),
            _accounts is null ? Task.CompletedTask : _accounts.DisposeAsync().AsTask(),
            _webui is null ? Task.CompletedTask : _webui.DisposeAsync().AsTask(),
            _agent is null ? Task.CompletedTask : _agent.DisposeAsync().AsTask(),
            _mcpChannelSignalR is null ? Task.CompletedTask : _mcpChannelSignalR.DisposeAsync().AsTask(),
            _mcpVault is null ? Task.CompletedTask : _mcpVault.DisposeAsync().AsTask(),
            _redis is null ? Task.CompletedTask : _redis.DisposeAsync().AsTask());

        if (_network is not null)
        {
            await _network.DeleteAsync();
        }

        if (_caddyPort != 0)
        {
            TestPort.Release(_caddyPort);
        }

        if (AppsPort != 0)
        {
            TestPort.Release(AppsPort);
        }
    }

    // Saved into the seeded store, so the agent's first catalogue for the channels is these; a
    // household that saved none runs the two templates.
    public const string ReaderAgent = "reader-agent";
    public const string DelegatingAgent = "delegating-agent";

    public static readonly AgentsSection Agents = new()
    {
        DefaultAgent = "test-agent",
        Agents =
        [
            new HouseholdAgent
            {
                Id = "test-agent",
                Definition = new AgentDefinition
                {
                    Id = "test-agent",
                    Name = "Test Agent",
                    Model = "~deepseek/deepseek-v4-flash-latest:nitro",
                    McpServerEndpoints = ["http://mcp-vault:8080/mcp"],
                    WhitelistPatterns = ["__none__"],
                    // A tool call on a plain greeting raises an approval no test asked for, which leaks
                    // onto every later page; the approval tests ask for one explicitly.
                    CustomInstructions =
                        "Use tools only when the message explicitly asks for an action that needs one; otherwise reply with plain text."
                }
            },
            // The attachment E2E needs a model that accepts image input, or the composer refuses the
            // send; no tool endpoints, so the reply is never an approval prompt.
            new HouseholdAgent
            {
                Id = "vision-agent",
                Definition = new AgentDefinition
                {
                    Id = "vision-agent",
                    Name = "Vision Agent",
                    Model = "google/gemini-3.1-flash-lite",
                    McpServerEndpoints = [],
                    WhitelistPatterns = ["__none__"]
                }
            },
            // Reads the vault through the filesystem feature's file_read, unasked: a video it reads is made
            // small in the agent's container and shown in the call (ReadMediaE2ETests); and shows the person a file of it
            // (ShowFileE2ETests).
            new HouseholdAgent
            {
                Id = ReaderAgent,
                Definition = new AgentDefinition
                {
                    Id = ReaderAgent,
                    Name = "Reader Agent",
                    Model = "~deepseek/deepseek-v4-flash-latest:nitro",
                    McpServerEndpoints = ["http://mcp-vault:8080/mcp"],
                    EnabledFeatures = ["filesystem"],
                    WhitelistPatterns = ["domain__filesystem__file_read", "domain__filesystem__file_show"]
                }
            },
            // Hands a task to the stack's one worker (the agent's `subAgents`), whose own calls are asked
            // about: a held approval is a worker still at work inside its call (TurnActivityE2ETests).
            // It names the vault because its worker reaches it: a worker reaches no server its parent
            // does not name.
            new HouseholdAgent
            {
                Id = DelegatingAgent,
                Definition = new AgentDefinition
                {
                    Id = DelegatingAgent,
                    Name = "Delegating Agent",
                    Model = "~deepseek/deepseek-v4-flash-latest:nitro",
                    McpServerEndpoints = ["http://mcp-vault:8080/mcp"],
                    EnabledFeatures = ["subagents"],
                    WhitelistPatterns = ["domain__subagents__*"]
                }
            },
            // Read from TestAgents rather than restated, so the Sugary E2E estimates with the agent she uses.
            new HouseholdAgent { Id = "sugary", Definition = TestAgents.Repository.Agents.Single(a => a.Id == "sugary") }
        ]
    };

    private static AgentsSection ElsewhereAgents => Agents with
    {
        Agents =
        [
            .. Agents.Agents,
            new HouseholdAgent
            {
                Id = AppReaderAgent,
                Definition = new AgentDefinition
                {
                    Id = AppReaderAgent,
                    Name = "App Reader",
                    Model = "~deepseek/deepseek-v4-flash-latest:nitro",
                    McpServerEndpoints = ["http://mcp-vault:8080/mcp"],
                    EnabledFeatures = ["filesystem"],
                    WhitelistPatterns = ["domain__filesystem__file_read", "domain__filesystem__glob", "domain__filesystem__file_info"]
                }
            }
        ]
    };

    // Saved into the seeded store, before any page has asked the hub for them.
    private static SpacesSection Spaces => new()
    {
        Spaces =
        [
            HouseholdSpace.Default,
            .. _spaces.Select((slug, index) => new HouseholdSpace
            {
                Slug = slug, Name = slug, AccentColor = SpaceConfig.DefaultAccentColor, Order = index + 1
            }),
            Kitchen
        ]
    };
}