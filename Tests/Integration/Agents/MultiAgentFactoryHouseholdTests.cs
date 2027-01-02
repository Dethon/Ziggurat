using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.Metrics;
using Domain.Exceptions;
using Domain.Monitor;
using Domain.Prompts;
using Domain.Security;
using Domain.Skills;
using Domain.Tools.SubAgents;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Mcp.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Server;
using Moq;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Integration.McpServers;
using Tests.Unit.Deployment;

namespace Tests.Integration.Agents;

// Agents built per household, through the real factory and the agent's own OpenRouter client
// against a fake model: a turn runs its household's agent, read from the household's configuration —
// with its name, its custom instructions, its language and its zone in the prompt the model is sent,
// and only the servers and tools its features leave it.
public sealed partial class MultiAgentFactoryHouseholdTests : IAsyncLifetime
{
    private const string Household = "0123456789abcdef0123456789abcdef";
    private const string Home = "fedcba9876543210fedcba9876543210";
    private const string HouseholdKey = "household-key";

    // Nothing answers here: a session that dialled it would fail to build, and the turn with it.
    private const string UnansweredScheduling = "http://127.0.0.1:9/mcp";

    // A Saturday in UTC, the host's zone here, that is still the Saturday in New York.
    private static readonly DateTimeOffset _now = new(2026, 10, 31, 15, 0, 0, TimeSpan.Zero);

    private string _scheduling = UnansweredScheduling;

    private readonly FakeHouseholds _households = new();
    private readonly KeyReports _reports = new();
    private readonly Mock<IThreadStateStore> _threads = new();
    private readonly Mock<ISkillPreloader> _preloader = new();
    private readonly List<MetricEvent> _published = [];

    // The household servers connected now, by name: the vault hosted below once a test puts it here.
    private readonly Dictionary<string, string> _online = [];
    private FakeOpenRouter _model = null!;

    // OpenAI, where a household's ChatGPT plan is spent: the same wire at another address.
    private FakeOpenRouter _openAi = null!;
    private RunningServer _vault = null!;

    private sealed record GatedSettings : IMcpHostSettings
    {
        public McpGateSettings Mcp => McpTestSecret.Gate;
    }

    [McpServerToolType]
    public sealed class VaultTools
    {
        [McpServerTool(Name = "recall")]
        [Description("Reads a note back.")]
        public static string Recall(string note) => note;
    }

    public async Task InitializeAsync()
    {
        _preloader.Setup(p => p.PreloadAsync(It.IsAny<SkillPreloadRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SkillPreload.NotAsked);
        _model = await FakeOpenRouter.StartAsync();
        _openAi = await FakeOpenRouter.StartAsync();
        _vault = await InMemoryMcpServer.StartAsync(services => services
            .AddToolServer(new GatedSettings())
            .WithTools<VaultTools>());
    }

    public async Task DisposeAsync()
    {
        await _model.DisposeAsync();
        await _openAi.DisposeAsync();
        await _vault.DisposeAsync();
    }

    [Fact]
    public async Task AHouseholdsTurn_RunsItsAgent_WithItsNameInstructionsLanguageAndZoneInThePrompt()
    {
        _households.Add(Household, isHome: false,
            new HouseholdSettings { Name = "Casa Pérez", TimeZone = "America/New_York", Language = "fr" },
            new AgentsSection
            {
                DefaultAgent = "ana",
                Agents = [new HouseholdAgent { Id = "ana", Template = "jonas", Name = "Ana", CustomInstructions = "Sign every answer with a rhyme." }]
            });

        var prompt = await TurnAsync("ana", Household);

        prompt.ShouldContain("You are Ana. " + AgentTemplates.Named("jonas")!.Description);
        prompt.ShouldContain("Sign every answer with a rhyme.");
        prompt.ShouldContain("You always reply in fr");
        prompt.ShouldContain("Today is Saturday, 2026-10-31, in the America/New_York time zone.");
    }

    // Not the voice template: a household answers aloud only once its owner adds an agent to do it.
    [Fact]
    public async Task ANewHousehold_HasTheTwoStartingTemplates()
    {
        _households.Add(Household, isHome: false, Settings(), new AgentsSection());
        var definitions = Definitions();

        var agents = await definitions.ForHouseholdAsync(Household);
        agents.DefaultAgent.ShouldBe("jonas");
        agents.Agents.Select(a => a.Id).ShouldBe(["jonas", "sugary"], ignoreOrder: true);
        (await TurnAsync("jonas", Household)).ShouldContain("You are Jonas.");
        (await TurnAsync("sugary", Household)).ShouldContain("You are Sugary.");
    }

    // The home's own agents are its seeded definitions, run as they were defined — nabu with its voice
    // section and its own Spanish — in the deployment's own zone, so with the date as every snapshot
    // holds it. Its servers are left out here, where none of them runs.
    [Fact]
    public async Task TheHomesTurn_RunsItsSeededDefinition()
    {
        var nabu = HomeAgents.Definition("nabu") with { McpServerEndpoints = [] };
        _households.Add(Home, isHome: true, Settings() with { Language = "en" }, new AgentsSection
        {
            DefaultAgent = "nabu", Agents = [new HouseholdAgent { Id = "nabu", Definition = nabu }]
        });

        var prompt = await TurnAsync("nabu", Home);

        prompt.ShouldContain("You are Nabu. " + nabu.Description);
        prompt.ShouldContain(VoicePrompt.Instructions);
        prompt.ShouldEndWith(LanguagePrompt.Build("es"));
        prompt.ShouldContain("Today is Saturday, 2026-10-31.");
    }

    // A turn acting for nobody — a fire whose delegation was not believed — runs the home's agents.
    [Fact]
    public async Task ATurnForNobody_RunsTheHomesAgents()
    {
        _households.Add(Home, isHome: true, Settings(), new AgentsSection
        {
            DefaultAgent = "jack",
            Agents = [new HouseholdAgent { Id = "jack", Template = "jonas", Name = "Jack of the house" }]
        });

        (await TurnAsync("jack", household: null)).ShouldContain("You are Jack of the house.");
    }

    // Scheduling off: its server is never dialled — nothing answers at its address, and the turn runs
    // anyway — and workers off: the model is offered no tool to spawn one.
    [Fact]
    public async Task AFeatureTurnedOff_RemovesItsServerAndItsTools()
    {
        var jonas = new AgentDefinition
        {
            Id = "jonas", Name = "Jonas", Model = "m",
            McpServerEndpoints = [UnansweredScheduling], EnabledFeatures = ["subagents"]
        };
        _households.Add(Household, isHome: false, Settings(),
            new AgentsSection { Agents = [new HouseholdAgent { Id = "jonas", Definition = jonas }] },
            new FeaturesSection { Scheduling = false, Workers = false });

        await TurnAsync("jonas", Household);

        Tools(_model.Requests[^1]).ShouldNotContain(tool => tool.Contains("subagents"));
    }

    // Whatever its features: asking its person is no feature a household turns on, it is how a turn reaches them.
    [Fact]
    public async Task APersonsAgent_IsOfferedTheQuestionForItsPerson()
    {
        var jonas = new AgentDefinition { Id = "jonas", Name = "Jonas", Model = "m", McpServerEndpoints = [], EnabledFeatures = [] };
        _households.Add(Household, isHome: false, Settings(),
            new AgentsSection { Agents = [new HouseholdAgent { Id = "jonas", Definition = jonas }] });

        await TurnAsync("jonas", Household);

        Tools(_model.Requests[^1]).ShouldContain(global::Domain.Tools.Ask.AskPersonTool.Callable);
    }

    [Fact]
    public async Task AnAgentThatRunsTools_IsOfferedItsToDoList_WhateverItsFeatures()
    {
        var jonas = new AgentDefinition { Id = "jonas", Name = "Jonas", Model = "m", McpServerEndpoints = [], EnabledFeatures = [] };
        var estimator = jonas with { Id = "estimator", Name = "Estimator", NoTools = true };
        _households.Add(Household, isHome: false, Settings(), new AgentsSection
        {
            Agents = [new HouseholdAgent { Id = "jonas", Definition = jonas }, new HouseholdAgent { Id = "estimator", Definition = estimator }]
        });

        await TurnAsync("jonas", Household);
        var offered = Tools(_model.Requests[^1]);
        await TurnAsync("estimator", Household);

        offered.ShouldContain(global::Domain.Tools.Todo.TodoTools.Write);
        offered.ShouldContain(global::Domain.Tools.Todo.TodoTools.Read);
        Tools(_model.Requests[^1]).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnAgentBuiltNotToAskItsPerson_IsNotOfferedTheQuestion()
    {
        var jonas = new AgentDefinition { Id = "jonas", Name = "Jonas", Model = "m", McpServerEndpoints = [], EnabledFeatures = [] };
        _households.Add(Household, isHome: false, Settings(),
            new AgentsSection { Agents = [new HouseholdAgent { Id = "jonas", Definition = jonas }] });

        await TurnAsync("jonas", Household, asksItsPerson: false);

        Tools(_model.Requests[^1]).ShouldNotContain(global::Domain.Tools.Ask.AskPersonTool.Callable);
    }

    [Fact]
    public async Task AFeatureLeftOn_KeepsItsTools()
    {
        var jonas = new AgentDefinition { Id = "jonas", Name = "Jonas", Model = "m", McpServerEndpoints = [], EnabledFeatures = ["subagents"] };
        _households.Add(Household, isHome: false, Settings(),
            new AgentsSection { Agents = [new HouseholdAgent { Id = "jonas", Definition = jonas }] });

        await TurnAsync("jonas", Household);

        Tools(_model.Requests[^1]).ShouldContain(tool => tool.Contains("subagents"));
    }

    // The other half of the server's withholding: left on, its address is dialled, and the session that needed it
    // fails before the model is asked anything. What is there answers as no such server does, which fails the dial at
    // once: one refused is dialled again after a while, and one unanswered is waited for.
    [Fact]
    public async Task AFeatureLeftOn_DialsItsServer()
    {
        var dialled = 0;
        var (port, app) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
            var built = builder.Build();
            built.MapFallback(() =>
            {
                Interlocked.Increment(ref dialled);
                return Results.Text("no server of tools");
            });
            return built;
        });
        await using var scheduling = app;
        _scheduling = $"http://127.0.0.1:{port}/mcp";
        var jonas = new AgentDefinition { Id = "jonas", Name = "Jonas", Model = "m", McpServerEndpoints = [_scheduling] };
        _households.Add(Household, isHome: false, Settings(),
            new AgentsSection { Agents = [new HouseholdAgent { Id = "jonas", Definition = jonas }] });

        await Should.ThrowAsync<Exception>(() => TurnAsync("jonas", Household));

        dialled.ShouldBePositive();
        _model.Requests.ShouldBeEmpty();
    }

    // A worker's profile is the deployment's and names the shared servers it may use; the household
    // that turned one off withholds it from its workers as from its agents.
    [Fact]
    public async Task AWorkerOfAHouseholdThatTurnedAServerOff_DoesNotDialIt()
    {
        _households.Add(Household, isHome: false, Settings(), Jonas(), new FeaturesSection { Scheduling = false });
        var factory = Factory();
        await using var worker = factory.CreateSubAgent(
            new SubAgentDefinition { Id = "worker", Name = "Worker", McpServerEndpoints = [UnansweredScheduling] },
            Mock.Of<IToolApprovalHandler>(),
            new SpawnContext("conv-1", "fran", [], UsesOutposts: false, "m", TenantId: Household,
                WithheldServers: [UnansweredScheduling]));

        await worker.RunStreamingAsync([new ChatMessage(ChatRole.User, "go")]).ToListAsync();

        _model.Requests.ShouldHaveSingleItem();
    }

    // A household's own servers, as the Jonas template names them: reached where the household set
    // them up (it holds a live credential for the name) and they are connected; named offline where
    // set up and not connected; and where never set up, neither reached nor named — a household is
    // not told every turn about a server it does not run.
    [Theory]
    [MemberData(nameof(OwnServerCases))]
    public async Task AHouseholdsOwnServer_IsReachedOnlyWhereItSetItUp(
        string server, bool setUp, bool connected, bool reached, bool namedOffline)
    {
        _households.Add(Household, isHome: false, Settings(), new AgentsSection(), ownServers: setUp ? [server] : []);
        Connect(connected, server);

        await TurnAsync("jonas", Household);

        Tools(_model.Requests[^1]).Any(tool => tool.EndsWith("__recall")).ShouldBe(reached);
        NamesOffline(_model.Requests[^1], server).ShouldBe(namedOffline);
    }

    // The kit's servers the template names, each set up and connected or not: the server hosted here
    // answers under whichever name a case gives it. One never set up is withheld by no rule of its name's,
    // so the first server alone stands for every one of them there.
    public static TheoryData<string, bool, bool, bool, bool> OwnServerCases() =>
        CasesFor("vault", "sandbox", "websearch", "printer");

    public static TheoryData<string, bool, bool, bool, bool> VoiceOwnServerCases() =>
        CasesFor("vault", "sandbox", "websearch", "printer", "homeassistant", "library");

    private static TheoryData<string, bool, bool, bool, bool> CasesFor(params string[] servers)
    {
        var cases = new TheoryData<string, bool, bool, bool, bool>
        {
            { servers[0], false, true, false, false },
            { servers[0], false, false, false, false }
        };
        foreach (var server in servers)
        {
            cases.Add(server, true, true, true, false);
            cases.Add(server, true, false, false, true);
        }

        return cases;
    }

    // The voice template's agent, added and named by an owner, reaches the kit's servers it names as
    // Jonas does — and Home Assistant and the library besides, since a command spoken to it reaches
    // everything the agent can do: each only where the household set it up.
    [Theory]
    [MemberData(nameof(VoiceOwnServerCases))]
    public async Task AnAgentFromTheVoiceTemplate_ReachesAnOwnServerOnlyWhereItsHouseholdSetItUp(
        string server, bool setUp, bool connected, bool reached, bool namedOffline)
    {
        _households.Add(Household, isHome: false, Settings(), Voz(), ownServers: setUp ? [server] : []);
        Connect(connected, server);

        await TurnAsync("nabu", Household);

        Tools(_model.Requests[^1]).Any(tool => tool.EndsWith("__recall")).ShouldBe(reached);
        NamesOffline(_model.Requests[^1], server).ShouldBe(namedOffline);
    }

    // Named by its owner and answering aloud wherever its turn comes from: the voice section is the
    // agent's, not the channel's, so a turn in chat carries it too.
    [Fact]
    public async Task AnAgentFromTheVoiceTemplate_IsNamedByItsOwner_AndReadsTheVoiceRules()
    {
        _households.Add(Household, isHome: false, Settings(), Voz());

        var prompt = await TurnAsync("nabu", Household);

        prompt.ShouldContain("You are Voz. " + AgentTemplates.Named(AgentTemplates.Nabu)!.Description);
        prompt.ShouldContain(VoicePrompt.Instructions);
    }

    // Voice is just another channel: an owner may have their Jonas answer aloud, and a conversation
    // opened on a satellite is served by it under the voice rules, whatever template it came from. The
    // same agent in the chat client writes as it always did.
    [Fact]
    public async Task AnAgentServingAVoiceConversation_ReadsTheVoiceRules_WhateverItsTemplate()
    {
        _households.Add(Household, isHome: false, Settings(), new AgentsSection
        {
            DefaultAgent = "jonas",
            VoiceAgent = "jonas",
            Agents = [new HouseholdAgent { Id = "jonas", Template = "jonas", Name = "Jonas" }]
        });

        (await TurnAsync("jonas", Household, channelId: ChannelIds.Voice)).ShouldContain(VoicePrompt.Instructions);
        (await TurnAsync("jonas", Household, channelId: ChannelIds.SignalR)).ShouldNotContain(VoicePrompt.Instructions);
    }

    // An accounts service from before households named the servers they set up says nothing of them:
    // nothing is set up, as every household but the home ran before.
    [Fact]
    public async Task AViewThatSaysNothingOfOwnServers_ReadsAsNoneSetUp()
    {
        _households.Add(Household, isHome: false, Settings(), new AgentsSection(), ownServers: null);
        Connect(true);

        await TurnAsync("jonas", Household);

        Tools(_model.Requests[^1]).ShouldNotContain(tool => tool.EndsWith("__recall"));
        NamesOffline(_model.Requests[^1], "vault").ShouldBeFalse();
    }

    // Set up or revoked between two turns of one conversation, the next turn follows: the agent was
    // built by the first, and asks which servers the household set up at every turn's start.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ASetUpChangedBetweenTwoTurnsOfAConversation_IsFollowedByTheSecond(bool before, bool after)
    {
        _households.Add(Household, isHome: false, Settings(), new AgentsSection(), ownServers: before ? ["vault"] : []);
        Connect(true);
        await using var agent = await Factory().CreateAsync(
            new AgentKey("conv-1", "jonas"), "fran", "jonas", Mock.Of<IToolApprovalHandler>(), tenantId: Household);
        var session = await agent.CreateSessionAsync();
        await agent.RunStreamingAsync([new ChatMessage(ChatRole.User, "hello")], session).ToListAsync();

        _households.Add(Household, isHome: false, Settings(), new AgentsSection(), ownServers: after ? ["vault"] : []);
        await agent.RunStreamingAsync([new ChatMessage(ChatRole.User, "and now?")], session).ToListAsync();

        Tools(_model.Requests[0]).Any(tool => tool.EndsWith("__recall")).ShouldBe(before);
        Tools(_model.Requests[^1]).Any(tool => tool.EndsWith("__recall")).ShouldBe(after);
        NamesOffline(_model.Requests[^1], "vault").ShouldBeFalse();
    }

    // A conversation's agent outlives its first turn, so it is asked before each later one whether its
    // household still defines it as built: a feature turned off or its instructions changed make it
    // stale, and the conversation builds it again; an unchanged household, or another agent's change,
    // leaves it as it is.
    [Fact]
    public async Task AnAgentTheHouseholdChangedSinceItWasBuilt_SaysItIsStale()
    {
        AgentsSection agents(string instructions) => new()
        {
            DefaultAgent = "ana",
            Agents =
            [
                new HouseholdAgent { Id = "ana", Template = "jonas", Name = "Ana", CustomInstructions = instructions },
                new HouseholdAgent { Id = "sugary", Template = "sugary", Name = "Sugary" }
            ]
        };
        _households.Add(Household, isHome: false, Settings(), agents("Rhyme."));
        await using var agent = await Factory().CreateAsync(
            new AgentKey("conv-1", "ana"), "fran", "ana", Mock.Of<IToolApprovalHandler>(), tenantId: Household);

        (await agent.IsStaleAsync(CancellationToken.None)).ShouldBeFalse();

        _households.Add(Household, isHome: false, Settings(), agents("Rhyme."), new FeaturesSection { Memory = false });
        (await agent.IsStaleAsync(CancellationToken.None)).ShouldBeTrue();

        _households.Add(Household, isHome: false, Settings(), agents("Sign every reply."));
        (await agent.IsStaleAsync(CancellationToken.None)).ShouldBeTrue();
        _households.Add(Household, isHome: false, Settings() with { MaxToolRounds = 20 }, agents("Rhyme."));
        (await agent.IsStaleAsync(CancellationToken.None)).ShouldBeTrue();

        // Removed: built again it is refused, and its conversation told nobody answers there. It went on answering.
        _households.Add(Household, isHome: false, Settings(), new AgentsSection
        {
            DefaultAgent = "sugary",
            Agents = [new HouseholdAgent { Id = "sugary", Template = "sugary", Name = "Sugary" }]
        });
        (await agent.IsStaleAsync(CancellationToken.None)).ShouldBeTrue();
    }

    // A long job's turn runs every round of calls its model asks for: a fixed cap of 50 stopped a
    // playtesting turn three times mid-work, with no word, and its person had to say "continue".
    [Fact]
    public async Task AHouseholdThatCapsNoToolRounds_RunsEveryRoundItsModelAsksFor()
    {
        _households.Add(Household, isHome: false, Settings(), new AgentsSection(), ownServers: ["vault"]);
        Connect(true);
        _model.Script([.. Enumerable.Repeat(FakeOpenRouter.CallingToolNamed("recall", """{"note":"n"}"""), 60)]);

        await TurnAsync("jonas", Household, Approving());

        _model.Requests[^1].ToolOutputs.Count.ShouldBe(60);
    }

    // An owner who wants a bound sets it, and the turn runs that many rounds of calls and no more: the
    // model's last ask is offered no tools to call.
    [Fact]
    public async Task AHouseholdsCapOnToolRounds_RunsThatManyRounds()
    {
        _households.Add(Household, isHome: false, Settings() with { MaxToolRounds = 3 }, new AgentsSection(), ownServers: ["vault"]);
        Connect(true);
        _model.Script([.. Enumerable.Repeat(FakeOpenRouter.CallingToolNamed("recall", """{"note":"n"}"""), 3)]);

        await TurnAsync("jonas", Household, Approving());

        _model.Requests[^1].ToolOutputs.Count.ShouldBe(3);
        _model.Requests[^1].ToolNames.ShouldBeEmpty();
    }

    // At the cap the model's last ask is offered no tools, and a call it writes anyway is never run: it is
    // answered so, rather than kept with no result, which told the next turn a file was written that never
    // was.
    [Fact]
    public async Task ACallWrittenPastTheCap_IsAnsweredAsNotRun()
    {
        _households.Add(Household, isHome: false, Settings() with { MaxToolRounds = 2 }, new AgentsSection(), ownServers: ["vault"]);
        Connect(true);
        string? recall = null;
        const string note = """{"note":"n"}""";
        _model.Script(
            request => FakeOpenRouter.CallingTool(recall = FakeModelReplies.ToolNamed(request, "recall")!, note),
            FakeOpenRouter.CallingToolNamed("recall", note),
            _ => FakeOpenRouter.CallingTool(recall!, note));
        await using var agent = await Factory().CreateAsync(
            new AgentKey("conv-1", "jonas"), "fran", "jonas", Approving(), tenantId: Household);

        var updates = await agent.RunStreamingAsync([new ChatMessage(ChatRole.User, "hello")]).ToListAsync();

        var results = updates.SelectMany(u => u.Contents).OfType<FunctionResultContent>().ToList();
        results.Count.ShouldBe(3);
        results[^1].Result!.ToString()!.ShouldContain("Not run: this turn reached its household's limit of 2 rounds of tool calls");
    }

    // A worker's profile is the deployment's, and names the vault for every household; one spawned for
    // a household that never set it up reaches it no more than its parent does, and names nothing.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWorkerOfAHousehold_ReachesItsVaultOnlyWhereTheHouseholdSetItUp(bool setUp)
    {
        _households.Add(Household, isHome: false, Settings(), new AgentsSection(), ownServers: setUp ? ["vault"] : []);
        Connect(true);
        await using var worker = Factory().CreateSubAgent(
            new SubAgentDefinition { Id = "worker", Name = "Worker", McpServerEndpoints = ["vault"] },
            Mock.Of<IToolApprovalHandler>(),
            new SpawnContext("conv-1", "fran", [], UsesOutposts: false, "m", TenantId: Household, Key: new ModelKey(HouseholdKey)));

        await worker.RunStreamingAsync([new ChatMessage(ChatRole.User, "go")]).ToListAsync();

        Tools(_model.Requests[^1]).Any(tool => tool.EndsWith("__recall")).ShouldBe(setUp);
        NamesOffline(_model.Requests[^1], "vault").ShouldBeFalse();
    }

    // A worker acts for its parent and reaches no own server its parent does not: a profile naming one
    // the parent's definition leaves out (Home Assistant, which no template names) does not reach it,
    // even where the household set it up.
    [Fact]
    public async Task AWorker_ReachesNoOwnServerItsParentDoesNotName()
    {
        _households.Add(Household, isHome: false, Settings(), new AgentsSection(), ownServers: ["homeassistant"]);
        Connect(true, "homeassistant");
        await using var worker = Factory().CreateSubAgent(
            new SubAgentDefinition { Id = "worker", Name = "Worker", McpServerEndpoints = ["homeassistant"] },
            Mock.Of<IToolApprovalHandler>(),
            new SpawnContext("conv-1", "fran", [], UsesOutposts: false, "m", TenantId: Household, Key: new ModelKey(HouseholdKey),
                Servers: ["vault"]));

        await worker.RunStreamingAsync([new ChatMessage(ChatRole.User, "go")]).ToListAsync();

        Tools(_model.Requests[^1]).ShouldNotContain(tool => tool.EndsWith("__recall"));
        NamesOffline(_model.Requests[^1], "homeassistant").ShouldBeFalse();
    }

    // The home's seeded agents name the servers its kit runs, and every one of them is the home's:
    // its view names none set up, and it reaches its vault as it always did.
    [Fact]
    public async Task TheHome_ReachesTheOwnServersItsSeededAgentsName()
    {
        var jonas = new AgentDefinition { Id = "jonas", Name = "Jonas", Model = "m", McpServerEndpoints = ["vault"] };
        _households.Add(Home, isHome: true, Settings(),
            new AgentsSection { Agents = [new HouseholdAgent { Id = "jonas", Definition = jonas }] }, ownServers: null);
        Connect(true);

        await TurnAsync("jonas", Home);

        Tools(_model.Requests[^1]).ShouldContain(tool => tool.EndsWith("__recall"));
    }

    // Who pays: every model call made for a household goes out on its own OpenRouter key, the home's
    // on the deployment's, and a household that set none is refused before anything is sent.
    [Fact]
    public async Task AHouseholdsTurn_IsSentWithItsOwnKey()
    {
        _households.Add(Household, isHome: false, Settings(), Jonas(), key: HouseholdKey);

        await TurnAsync("jonas", Household);

        _model.Requests.ShouldHaveSingleItem().Authorization.ShouldBe($"Bearer {HouseholdKey}");
    }

    // The home with no key of its own is paid with the deployment's.
    [Fact]
    public async Task TheHomesTurn_WithNoKeyOfItsOwn_IsSentWithTheDeploymentsKey()
    {
        _households.Add(Home, isHome: true, Settings(), Jonas(), key: null);

        await TurnAsync("jonas", Home);

        _model.Requests.ShouldHaveSingleItem().Authorization.ShouldBe("Bearer deployment-key");
    }

    // A key saved on the home's keys page takes priority over the deployment's (user, 2026-11-13), so
    // the deployment's .env may hold none at all.
    [Theory]
    [InlineData("deployment-key")]
    [InlineData("")]
    public async Task TheHomesTurn_WithAKeyOfItsOwn_IsSentWithItsOwnKey(string deploymentKey)
    {
        _households.Add(Home, isHome: true, Settings(), Jonas(), key: "homes-own-key");
        _deploymentKey = deploymentKey;

        await TurnAsync("jonas", Home);

        _model.Requests.ShouldHaveSingleItem().Authorization.ShouldBe("Bearer homes-own-key");
    }

    [Fact]
    public async Task AHouseholdWithNoKey_IsRefusedItsTurn_AndNothingIsSent()
    {
        _households.Add(Household, isHome: false, Settings(), Jonas(), key: null);

        var refused = await Should.ThrowAsync<HouseholdWithoutKeyException>(() => TurnAsync("jonas", Household));

        refused.HouseholdId.ShouldBe(Household);
        _model.Requests.ShouldBeEmpty();
    }

    // The home with no key of its own is paid with the deployment's. A deployment whose .env left it empty refuses the turn
    // as a household without a key is refused, saying so; building it threw out of the turn's setup and
    // the person was answered nothing at all.
    [Fact]
    public async Task TheHome_OnADeploymentWithNoKey_IsRefusedItsTurn_AndNothingIsSent()
    {
        _households.Add(Home, isHome: true, Settings(), Jonas(), key: null);
        _deploymentKey = "";

        var refused = await Should.ThrowAsync<HouseholdWithoutKeyException>(() => TurnAsync("jonas", Home));

        refused.HouseholdId.ShouldBe(Home);
        _model.Requests.ShouldBeEmpty();
    }

    // A worker runs its parent's model for its parent's household, and so on its parent's key.
    [Fact]
    public async Task AWorkerSpawnedByAHouseholdsAgent_IsSentWithThatHouseholdsKey()
    {
        _households.Add(Household, isHome: false, Settings(), new AgentsSection
        {
            Agents =
            [
                new HouseholdAgent
                {
                    Id = "jonas",
                    Definition = new AgentDefinition
                    {
                        Id = "jonas", Name = "Jonas", Model = "m", McpServerEndpoints = [], EnabledFeatures = ["subagents"]
                    }
                }
            ]
        }, key: HouseholdKey);
        _model.Script(FakeOpenRouter.CallingTool(
            $"domain__subagents__{SubAgentRunTool.Name}", """{"subAgentId":"worker","prompt":"go"}"""));

        var approves = new Mock<IToolApprovalHandler>();
        approves.Setup(a => a.RequestApprovalAsync(It.IsAny<ApprovalAsk>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ToolApprovalResult.Approved);

        await TurnAsync("jonas", Household, approves.Object);

        // The parent's call, the worker's, and the parent's again with the worker's answer.
        _model.Requests.Count.ShouldBe(3);
        _model.Requests.ShouldAllBe(request => request.Authorization == $"Bearer {HouseholdKey}");
    }

    [Fact]
    public async Task AWorkerOfTheHome_IsSentWithTheDeploymentsKey()
    {
        _households.Add(Home, isHome: true, Settings(), Jonas());
        await using var worker = Factory().CreateSubAgent(
            new SubAgentDefinition { Id = "worker", Name = "Worker", McpServerEndpoints = [] },
            Mock.Of<IToolApprovalHandler>(),
            new SpawnContext("conv-1", "fran", [], UsesOutposts: false, "m", TenantId: Home));

        await worker.RunStreamingAsync([new ChatMessage(ChatRole.User, "go")]).ToListAsync();

        _model.Requests.ShouldHaveSingleItem().Authorization.ShouldBe("Bearer deployment-key");
    }

    // A household's own key that OpenRouter refuses in a turn is said to the accounts service, which
    // shows it rejected on the owner's keys page; the turn still fails as it would have.
    [Fact]
    public async Task AHouseholdsOwnKeyOpenRouterRefusesInATurn_IsReportedForThatHousehold()
    {
        _households.Add(Household, isHome: false, Settings(), Jonas(), key: HouseholdKey);
        _model.Refuse(HttpStatusCode.Unauthorized);

        await Should.ThrowAsync<Exception>(() => TurnAsync("jonas", Household));

        await Eventually.Until(() => !_reports.Households.IsEmpty, "the refused key to be reported");
        _reports.Households.ShouldBe([Household]);
    }

    // What the person is told when their household's own key fails: a sentence saying what an owner
    // can do about it, never the provider's status line.
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, RefusalAnswers.KeyRefused)]
    [InlineData(HttpStatusCode.PaymentRequired, RefusalAnswers.OutOfCredit)]
    public async Task AHouseholdsOwnKeyFailingInATurn_IsRefusedInWordsAnOwnerCanActOn(HttpStatusCode status, string answer)
    {
        _households.Add(Household, isHome: false, Settings(), Jonas(), key: HouseholdKey);
        _model.Refuse(status);

        var refusal = await Should.ThrowAsync<TurnRefusedException>(() => TurnAsync("jonas", Household));

        refusal.Message.ShouldBe(answer);
    }

    // The deployment's key is the operator's to fix, and nothing a person is told helps them do it.
    [Fact]
    public async Task TheDeploymentsKeyRefused_FailsAsTheProviderSaidIt()
    {
        _households.Add(Home, isHome: true, Settings(), Jonas(), key: null);
        _model.Refuse(HttpStatusCode.Unauthorized);

        var failure = await Should.ThrowAsync<Exception>(() => TurnAsync("jonas", Home));

        failure.ShouldNotBeOfType<TurnRefusedException>();
    }

    // The deployment's key is nobody's to fix on a keys page, and a key out of credit is not refused.
    [Theory]
    [InlineData(true, HttpStatusCode.Unauthorized)]
    [InlineData(false, HttpStatusCode.PaymentRequired)]
    public async Task ARefusalThatIsNotAHouseholdsKeyRefused_IsNotReported(bool home, HttpStatusCode status)
    {
        _households.Add(home ? Home : Household, isHome: home, Settings(), Jonas(), key: home ? null : HouseholdKey);
        _model.Refuse(status);

        await Should.ThrowAsync<Exception>(() => TurnAsync("jonas", home ? Home : Household));

        await Eventually.Settle();
        _reports.Households.ShouldBeEmpty();
    }

    // A home signed in to a ChatGPT plan has the models the plan serves billed to it, on the token the
    // accounts service lends, and the rest to the deployment's key.
    [Theory]
    [InlineData("openai/gpt-6-luna", true)]
    [InlineData("z-ai/glm-5.2", false)]
    public async Task AHomeWithAPlan_PaysWithItForTheModelsItServes(string model, bool plan)
    {
        _households.Add(Home, isHome: true, Settings(), Jonas(model), key: null, plan: _plan);

        await AskAsync("jonas", Home);

        (plan ? _openAi : _model).Requests.ShouldHaveSingleItem().Authorization
            .ShouldBe(plan ? "Bearer plan-token" : "Bearer deployment-key");
        (plan ? _model : _openAi).Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task APlanAtItsLimit_LeavesTheTurnToTheDeploymentsKey()
    {
        _households.Add(Home, isHome: true, Settings(), Jonas("openai/gpt-6-luna"), key: null, plan: _plan);
        _openAi.Refuse(HttpStatusCode.TooManyRequests, code: "subscription_sharing_usage_limit_exceeded");

        await AskAsync("jonas", Home);

        _model.Requests.ShouldHaveSingleItem().Body["model"]!.GetValue<string>().ShouldBe("openai/gpt-6-luna");
    }

    // Its owner keeps OpenRouter from answering for OpenAI's models: the deployment's key is there and is not
    // spent, and an agent on one of them the plan does not have runs on one it does.
    [Fact]
    public async Task AHomeThatKeepsOpenRouterOut_IsToldOfThePlansLimit_WithTheDeploymentsKeyUnspent()
    {
        _households.Add(Home, isHome: true, Settings(), Jonas("openai/gpt-6-luna"), key: null, plan: _plan with { AllowsOpenRouter = false });
        _openAi.Refuse(HttpStatusCode.TooManyRequests, code: "subscription_sharing_usage_limit_exceeded");

        (await Should.ThrowAsync<TurnRefusedException>(() => AskAsync("jonas", Home))).Message.ShouldBe(RefusalAnswers.PlanLimitReached);

        _model.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task AHomeThatKeepsOpenRouterOut_RunsAnAgentOnAModelThePlanServes()
    {
        _households.Add(Home, isHome: true, Settings(), Jonas("openai/gpt-7"), key: null, plan: _plan with { AllowsOpenRouter = false });

        await AskAsync("jonas", Home);

        _openAi.Requests.ShouldHaveSingleItem().Body["model"]!.GetValue<string>().ShouldBe("gpt-6-luna");
        _model.Requests.ShouldBeEmpty();
    }

    // A deployment with no key at all: the plan answers for the home alone, with a model it serves where
    // the agent's is not one, as its picker shows.
    [Theory]
    [InlineData("openai/gpt-6-sol", "gpt-6-sol")]
    [InlineData("z-ai/glm-5.2", "gpt-6-luna")]
    public async Task AHomeWithAPlanAndNoKey_RunsAnAgentOnAModelThePlanServes(string model, string asked)
    {
        _deploymentKey = "";
        _households.Add(Home, isHome: true, Settings(), Jonas(model), key: null, plan: _plan);

        await AskAsync("jonas", Home);

        _openAi.Requests.ShouldHaveSingleItem().Body["model"]!.GetValue<string>().ShouldBe(asked);
        _model.Requests.ShouldBeEmpty();
    }

    // OpenAI takes far more on a plan than the window it lists for the model (791,745 tokens where it
    // listed 272,000, 2026-12-13), so nobody's conversation is cut to that: it lost its oldest messages,
    // and the prompt cached of them, to a limit that was never there.
    [Fact]
    public async Task AHomeWithAPlanAndNoKey_IsSentItsConversationWhole_PastTheWindowThePlanLists()
    {
        _deploymentKey = "";
        var listed = _plan with { Models = [new ChatGptPlanModel("gpt-6-luna", ContextWindow: 2_000)] };
        _households.Add(Home, isHome: true, Settings(), Jonas("openai/gpt-6-luna"), key: null, plan: listed);

        await AskAsync(
            "jonas", Home, messages: [new(ChatRole.User, "the first ask " + new string('x', 40_000)), new(ChatRole.Assistant, "Done."), new(ChatRole.User, "hello")]);

        _openAi.Requests.ShouldHaveSingleItem().Body.ToJsonString().ShouldContain("the first ask");
    }

    [Fact]
    public async Task AHomeWithAPlanAndNoKey_IsToldWhenThePlanReachesItsLimit()
    {
        _deploymentKey = "";
        _households.Add(Home, isHome: true, Settings(), Jonas("openai/gpt-6-luna"), key: null, plan: _plan);
        _openAi.Refuse(HttpStatusCode.TooManyRequests, code: "subscription_sharing_usage_limit_exceeded");

        (await Should.ThrowAsync<TurnRefusedException>(() => AskAsync("jonas", Home))).Message.ShouldBe(RefusalAnswers.PlanLimitReached);
    }

    [Fact]
    public async Task AWorkerOfAHomeWithAPlan_IsPaidForByThePlan()
    {
        _households.Add(Home, isHome: true, Settings(), Jonas("openai/gpt-6-luna", ["subagents"]), key: null, plan: _plan);
        _openAi.Script(FakeOpenRouter.CallingTool(
            $"domain__subagents__{SubAgentRunTool.Name}", """{"subAgentId":"worker","prompt":"go"}"""));

        await AskAsync("jonas", Home, Approving());

        // The parent's call, the worker's, and the parent's again with the worker's answer.
        _openAi.Requests.Count.ShouldBe(3);
        _model.Requests.ShouldBeEmpty();
        // A whole turn's requests, tools and all, say nothing OpenAI does not take on a plan.
        string[] taken =
        [
            "model", "input", "instructions", "include", "store", "stream", "reasoning", "text", "tool_choice", "parallel_tool_calls",
            "prompt_cache_key"
        ];
        _openAi.Requests.SelectMany(r => r.Body.Select(field => field.Key)).Except(taken).ShouldBeEmpty();
        _openAi.Requests[0].Body["input"]![0]!["type"]!.GetValue<string>().ShouldBe("additional_tools");
    }

    private static readonly ChatGptPlan _plan = new("connection-1", [new("gpt-6-luna"), new("gpt-6-sol")]);

    private async Task AskAsync(
        string agentId, string household, IToolApprovalHandler? approvals = null, ChatMessage[]? messages = null)
    {
        await using var agent = await Factory().CreateAsync(
            new AgentKey("conv-1", agentId), "fran", agentId, approvals ?? Mock.Of<IToolApprovalHandler>(), tenantId: household);

        await agent.RunStreamingAsync(messages ?? [new ChatMessage(ChatRole.User, "hello")]).ToListAsync();
    }

    private static AgentsSection Jonas(string model = "m", string[]? features = null) => new()
    {
        Agents =
        [
            new HouseholdAgent
            {
                Id = "jonas",
                Definition = new AgentDefinition
                {
                    Id = "jonas", Name = "Jonas", Model = model, McpServerEndpoints = [], EnabledFeatures = features ?? []
                }
            }
        ]
    };

    // An owner's voice agent, added from the template under a name of their own.
    private static AgentsSection Voz() => new()
    {
        DefaultAgent = "nabu",
        Agents = [new HouseholdAgent { Id = AgentTemplates.Nabu, Template = AgentTemplates.Nabu, Name = "Voz" }]
    };

    private async Task<string> TurnAsync(
        string agentId, string? household, IToolApprovalHandler? approvals = null, string? channelId = null,
        bool asksItsPerson = true)
    {
        await using var agent = await Factory().CreateAsync(
            new AgentKey("conv-1", agentId), "fran", agentId, approvals ?? Mock.Of<IToolApprovalHandler>(), tenantId: household,
            channelId: channelId, asksItsPerson: asksItsPerson);

        await agent.RunStreamingAsync([new ChatMessage(ChatRole.User, "hello")]).ToListAsync();

        return _model.Requests[^1].SystemPrompt.ShouldNotBeNull();
    }

    private static IToolApprovalHandler Approving()
    {
        var approves = new Mock<IToolApprovalHandler>();
        approves.Setup(a => a.RequestApprovalAsync(It.IsAny<ApprovalAsk>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ToolApprovalResult.Approved);
        return approves.Object;
    }

    private string _deploymentKey = "deployment-key";

    private MultiAgentFactory Factory()
    {
        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(new FakeTimeProvider(_now))
            .AddSingleton(_threads.Object)
            .AddSingleton(_preloader.Object)
            .AddSingleton<IHouseholdKeyReports>(_reports)
            .AddSingleton<IOwnServers>(new InProcessOwnServers(_online))
            .AddSingleton(McpTestSecret.CallTokens)
            .AddSingleton(new ChatGptPlanSessions(
                new PlanTokens(), new ChatGptPlanOptions { ApiUrl = _openAi.ApiUrl }, TimeProvider.System))
            .BuildServiceProvider();

        return new MultiAgentFactory(
            services,
            Definitions(),
            new OpenRouterConfig
            {
                ApiUrl = _model.ApiUrl, ApiKey = _deploymentKey,
                PatchableModelIds = ["z-ai/glm-5.2", "openai/gpt-6-luna", "openai/gpt-6-sol"]
            },
            new DomainToolRegistry([new SubAgentToolFeature(new SubAgentRegistryOptions
            {
                SubAgents = [new SubAgentDefinition { Id = "worker", Name = "Worker", McpServerEndpoints = [] }]
            })]),
            Publishing());
    }

    private IMetricsPublisher Publishing()
    {
        var publisher = new Mock<IMetricsPublisher>();
        publisher.Setup(p => p.Publish(It.IsAny<MetricEvent>())).Callback<MetricEvent>(e =>
        {
            lock (_published)
            {
                _published.Add(e);
            }
        });
        return publisher.Object;
    }

    private AgentDefinitionProvider Definitions() =>
        new(new HouseholdAgentSource(_households, new SharedServers { Scheduling = _scheduling }), new CustomAgentRegistry());

    private static HouseholdSettings Settings() => new() { Name = "Casa", TimeZone = "UTC" };

    private void Connect(bool connected, string server = "vault")
    {
        if (connected)
        {
            _online[server] = _vault.Endpoint;
        }
        else
        {
            _online.Remove(server);
        }
    }

    // The offline line naming that server and no other.
    private static bool NamesOffline(FakeOpenRouter.Request request, string server) =>
        request.Body.ToJsonString().Contains($"Offline household servers: {server}.");

    private static IReadOnlyList<string> Tools(FakeOpenRouter.Request request) =>
        [.. (request.Body["tools"] as JsonArray ?? []).Select(tool => tool?["name"]?.GetValue<string>() ?? "")];

    private sealed class PlanTokens : IChatGptPlanTokens
    {
        public Task<ChatGptPlanToken?> ChatGptPlanTokenAsync(string householdId, string? refused, CancellationToken ct) =>
            Task.FromResult<ChatGptPlanToken?>(new ChatGptPlanToken(_plan.Connection, "plan-token", 3600));
    }

    // What the accounts service was told of keys refused in use.
    private sealed class KeyReports : IHouseholdKeyReports
    {
        public ConcurrentQueue<string> Households { get; } = new();

        public Task OpenRouterKeyRefusedAsync(string householdId, CancellationToken ct)
        {
            Households.Enqueue(householdId);
            return Task.CompletedTask;
        }
    }

    // A household's configuration as the accounts service would answer the agent, the home asked for
    // by name answered as the home.
    private sealed class FakeHouseholds : IHouseholdConfiguration
    {
        private readonly Dictionary<string, AgentHouseholdConfig> _households = [];

        public void Add(
            string id, bool isHome, HouseholdSettings settings, AgentsSection agents, FeaturesSection? features = null,
            string? key = HouseholdKey, IReadOnlyList<string>? ownServers = null, ChatGptPlan? plan = null,
            bool suspended = false) =>
            _households[id] = new AgentHouseholdConfig(
                id, isHome, settings, agents, features ?? new FeaturesSection(), new SpacesSection(), key,
                OwnServers: ownServers)
            { ChatGptPlan = plan, Suspended = suspended };

        public Task<AgentHouseholdConfig> ForAgentAsync(string householdId, CancellationToken ct) =>
            Task.FromResult(householdId == HouseholdConfigProtocol.HomeHousehold
                ? _households.Values.Single(h => h.IsHome)
                : _households[householdId]);

        public Task<HouseholdSettings> SettingsAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
            throw new NotSupportedException();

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
}