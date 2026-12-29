using System.Text.RegularExpressions;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.Tools.FileSystem;
using Domain.Tools.Web;
using Infrastructure.Agents;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents;

public sealed class AgentSpecProjectionTests
{
    private static readonly ProviderRouting _globalRouting = new() { Sort = ProviderSort.Throughput };
    private static readonly ProviderRouting _declaredRouting = new() { Sort = ProviderSort.Latency };

    private static readonly OpenRouterConfig _openRouter = new()
    {
        ApiUrl = "http://test",
        ApiKey = "test-key",
        MaxContextTokens = 200_000,
        ProviderRouting = _globalRouting,
        PatchableModelIds = ["model-a", "model-b"]
    };

    private static readonly AgentDefinition _agentDefinition = new()
    {
        Id = "jack",
        Name = "Jack",
        Description = "The agent",
        Model = "z-ai/glm-5.2",
        McpServerEndpoints = ["http://tools"],
        WhitelistPatterns = ["allow-*"],
        CustomInstructions = "Be helpful",
        Language = "es",
        EnabledFeatures = ["memory", "subagents", "filesystem.text_read"],
        MaxContextTokens = 100_000,
        ReasoningEffort = "high",
        ProviderRouting = _declaredRouting
    };

    // Names no model and no routing: a worker has neither to name. Both are its parent's.
    private static readonly SubAgentDefinition _subAgentDefinition = new()
    {
        Id = "worker",
        Name = "Worker",
        Description = "The subagent",
        McpServerEndpoints = ["http://tools"],
        CustomInstructions = "Be brief",
        Language = "es",
        EnabledFeatures = ["memory", "subagents", "filesystem.text_read"],
        MaxContextTokens = 50_000,
        ReasoningEffort = "low"
    };

    private static AgentSpec AgentSpec() => AgentSpecProjection.ForAgent(
        _agentDefinition, new AgentKey("conv-1", "jack"), "fran", _openRouter,
        _patchable, lemonadeHostAddress: null,
        _credentials, new DeploymentEndpoints(_agentDefinition.McpServerEndpoints), logger: null);

    // What the parent above resolves to, handed down the way the factory hands it: off the
    // parent's own spec, so a worker can never be spawned on a model its parent is not running.
    private static SpawnContext Spawn(bool usesOutposts = false) =>
        new("conv-1", "fran", ["allow-*"], usesOutposts, AgentSpec().Model, AgentSpec().ProviderRouting);

    private static AgentSpec SubAgentSpec() => AgentSpecProjection.ForSubAgent(
        _subAgentDefinition, Spawn(), _openRouter, _patchable, lemonadeHostAddress: null, _credentials, null);

    private static readonly FixedPatchableModelSource _patchable = new(["model-a", "model-b"]);

    // A credential per server, keyed by host: "tools" is the one server both definitions dial.
    private static readonly McpCredentials _credentials = new(new Dictionary<string, string>
    {
        ["tools"] = "tools-secret",
        ["mcp-vault"] = "vault-secret",
        ["mcp-sandbox"] = "sandbox-secret"
    });

    // One row per field the two paths resolve, so a new difference is a new row rather than a
    // new test. A row whose two expectations are equal is a difference this change removed on
    // purpose, and the table is where that is stated.
    public static IEnumerable<object?[]> FieldsToCompare =>
    [
        Row("display name", s => s.DisplayName, "Jack-conv-1", "subagent-worker"),
        // The identity section opens the prompt, so a conversation id in it would make every
        // new conversation miss the host's cached prefix from the previous one.
        Row("prompt name", s => s.PromptName, "Jack", "subagent-worker"),
        Row("routing session id", s => WithoutSpawnId(s.RoutingSessionId),
            "jack:conv-1", "subagent-worker:<spawn>"),
        Row("conversation id", s => s.ConversationId, "conv-1", "conv-1"),
        // The figures are keyed by the agent's id, which a household's rename leaves alone, and shown
        // under the name it goes by.
        Row("metrics identity", s => (s.AgentId, s.MetricsAgentName), ("jack", "Jack"), ("worker", "Worker")),
        // A worker spawned for no kept run, as this one is, keeps nothing: what one spawned for a run
        // keeps is the test below the table.
        Row("keeps history", s => s.KeepsHistory, true, false),
        // The key the history is stored under, which its summary is kept beside. A worker carries its
        // parent's conversation id and is no part of that history: it reads and writes no summary of it,
        // and where its run is kept nowhere, none at all.
        Row("own history", s => s.OwnHistory, new AgentKey("conv-1", "jack").ToString(), null),
        // A mount verdict answers "did the agent you registered with mount you", so a delegated
        // task's collision set is nobody's business at the machine.
        // A worker names no model: it runs the one its parent runs, whoever the parent is.
        Row("model", s => s.Model, "z-ai/glm-5.2", "z-ai/glm-5.2"),
        // The parent's list, so a turn the person moved to another model moves its workers with
        // it — the worker resolves the same patch against the same whitelist the parent did.
        Row("patchable model ids", s => s.PatchableModels.Ids,
            new[] { "model-a", "model-b" }, new[] { "model-a", "model-b" }),
        Row("enabled features", s => s.EnabledFeatures,
            new[] { "memory", "subagents", "filesystem.text_read" },
            new[] { "memory", "filesystem.text_read" }),
        Row("filesystem enabled tools", s => s.FilesystemEnabledTools,
            new[] { "text_read" }, new[] { "text_read" }),
        Row("whitelist patterns", s => s.WhitelistPatterns,
            new[] { "allow-*" }, new[] { "allow-*" }),
        // A handoff only ever comes from a conversation a person is in. A worker's calls carry its
        // parent's context, so the server cannot tell them apart; the worker is simply not given
        // the tool, and reports a login wall to its parent instead.
        Row("withheld tools", s => s.WithheldTools.Order().ToArray(),
            Array.Empty<string>(), new[] { WebLoginTool.Name, WebHandoffTool.Name, WebLoginsTool.Name }.Order().ToArray()),
        // Routing says who serves a model, so it travels with the model: the worker gets what
        // its parent resolved, not the global default it would fall back to on its own.
        Row("provider routing", s => s.ProviderRouting, _declaredRouting, _declaredRouting)
    ];

    [Theory]
    [MemberData(nameof(FieldsToCompare))]
    public void Project_AComparedField_HasTheStatedValueOnEachPath(
        string _, Func<AgentSpec, object?> read, object? expectedForAgent, object? expectedForSubAgent)
    {
        read(AgentSpec()).ShouldBe(expectedForAgent);
        read(SubAgentSpec()).ShouldBe(expectedForSubAgent);
    }

    // A kept run is its worker's own history, under the run's key and never its parent's: what the
    // worker's requests are read through the summary of, as its parent's are through its conversation's.
    [Fact]
    public void ForSubAgent_SpawnedForAKeptRun_KeepsItsHistoryUnderTheRunsKey()
    {
        var run = new WorkerRunKey(new AgentKey("conv-1", "jack"), "0a1b2c3d");

        var worker = AgentSpecProjection.ForSubAgent(
            _subAgentDefinition, Spawn() with { Run = run }, _openRouter, _patchable, lemonadeHostAddress: null, _credentials, null);

        worker.KeepsHistory.ShouldBeTrue();
        worker.OwnHistory.ShouldBe(run.ToString());
    }

    // Two flags rather than one, and the whole table is the argument for it: the parent is the
    // ceiling, so a worker cannot reach a machine its parent cannot, and the worker's own
    // definition is the second yes, so adding a narrow profile to the shipped settings does not
    // hand it every registered laptop. ADR-0028 has the alternatives and why they lose.
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void ForSubAgent_TheOutpostsOptIn_IsTheParentsAndItsOwn(
        bool parent, bool ownDefinition, bool expected)
    {
        AgentSpecProjection.ForSubAgent(
                _subAgentDefinition with { UsesOutposts = ownDefinition },
                Spawn(usesOutposts: parent), _openRouter, _patchable, lemonadeHostAddress: null,
                _credentials, null)
            .UsesOutposts.ShouldBe(expected);
    }

    // A worker has no person to show a file to: its answer goes to the agent that spawned it, whose reply
    // is the one that hands files over. Offered the tool, it would say a file was shown that nobody got.
    [Fact]
    public void ForSubAgent_TheFilesystemFeature_OffersEveryFileToolButShowingThePersonOne()
    {
        var worker = AgentSpecProjection.ForSubAgent(
            _subAgentDefinition with { EnabledFeatures = ["filesystem"] },
            Spawn(), _openRouter, _patchable, lemonadeHostAddress: null, _credentials, null);

        worker.FilesystemEnabledTools.ShouldBe(
            FileSystemToolFeature.AllToolKeys.Except([VfsFileShowTool.Key]), ignoreOrder: true);
        AgentSpecProjection.ExtractFilesystemEnabledTools(["filesystem"]).ShouldContain(VfsFileShowTool.Key);
    }

    // A worker's calls are its parent household's turn as much as its parent's are, so it runs as many
    // rounds of them as that household allows.
    [Theory]
    [InlineData(null)]
    [InlineData(7)]
    public void ForSubAgent_TheToolRoundsCap_IsTheParentHouseholds(int? rounds) =>
        AgentSpecProjection.ForSubAgent(
                _subAgentDefinition, Spawn() with { MaxToolRounds = rounds }, _openRouter, _patchable,
                lemonadeHostAddress: null, _credentials, null)
            .MaxToolRounds.ShouldBe(rounds);

    // One credential no longer opens every server: each endpoint presents its own host's, so a
    // leak from one container opens that container alone.
    [Fact]
    public void EachConfiguredEndpoint_PresentsItsOwnHostsCredential()
    {
        string[] endpoints = ["http://mcp-vault:8080/mcp", "http://mcp-sandbox:8080/mcp"];

        Project(_agentDefinition with { McpServerEndpoints = endpoints }).McpServerEndpoints.ShouldBe(
        [
            McpServerEndpoint.Configured("http://mcp-vault:8080/mcp", "vault-secret"),
            McpServerEndpoint.Configured("http://mcp-sandbox:8080/mcp", "sandbox-secret")
        ]);
        AgentSpecProjection.ForSubAgent(
                _subAgentDefinition with { McpServerEndpoints = endpoints }, Spawn(), _openRouter, _patchable,
                lemonadeHostAddress: null, _credentials, null)
            .McpServerEndpoints.ShouldBe(
            [
                McpServerEndpoint.Configured("http://mcp-vault:8080/mcp", "vault-secret"),
                McpServerEndpoint.Configured("http://mcp-sandbox:8080/mcp", "sandbox-secret")
            ]);
    }

    // A worker acts for its parent, so its profile is a ceiling it shares with the parent's own list:
    // a server the profile names and the parent does not is not the worker's, a shared server as much
    // as an own one. Compared as servers, so a host spelt in capitals is the same server.
    [Fact]
    public void ForSubAgent_AServerItsParentDoesNotName_IsNotReached()
    {
        var worker = _subAgentDefinition with
        {
            McpServerEndpoints = ["http://mcp-apps:8080/mcp", "http://mcp-timers:8080/mcp", "vault", "printer"]
        };

        var spec = AgentSpecProjection.ForSubAgent(
            worker, Spawn() with { Servers = ["http://MCP-APPS:8080/mcp", "vault"] }, _openRouter, _patchable,
            lemonadeHostAddress: null, _credentials, null);

        spec.McpServerEndpoints.Select(e => e.Address).ShouldBe(["http://mcp-apps:8080/mcp", "vault"]);
        spec.WithheldServers.ShouldBeEmpty();
    }

    // A spawn no parent agent made puts no bound: the profile is all there is to go by.
    [Fact]
    public void ForSubAgent_WithNoParentToBoundIt_ReachesWhatItsProfileNames()
    {
        var worker = _subAgentDefinition with { McpServerEndpoints = ["http://mcp-apps:8080/mcp", "vault"] };

        AgentSpecProjection.ForSubAgent(
                worker, Spawn(), _openRouter, _patchable, lemonadeHostAddress: null, _credentials, null)
            .McpServerEndpoints.Select(e => e.Address).ShouldBe(["http://mcp-apps:8080/mcp", "vault"]);
    }

    // What a built app's ask declares each server by rides on its endpoint, named from the household's
    // shared servers: a shared server's key, a household server's own name, nothing for any other address.
    [Fact]
    public void ForAgent_EachEndpoint_CarriesTheNameItIsConfiguredUnder()
    {
        var definition = _agentDefinition with
        {
            McpServerEndpoints = ["http://mcp-sugary:8080/mcp", "vault", "http://mcp-vault:8080/mcp"]
        };
        var household = HouseholdAgents.Fixed([definition]) with
        {
            SharedServers = new SharedServers { Sugary = "http://mcp-sugary:8080/mcp" }
        };

        AgentSpecProjection.ForAgent(
                definition, new AgentKey("conv-1", "jack"), "fran", _openRouter, _patchable, lemonadeHostAddress: null,
                _credentials, new DeploymentEndpoints(definition.McpServerEndpoints), logger: null, household: household)
            .McpServerEndpoints.Select(e => e.ConfiguredName).ShouldBe(["sugary", "vault", null]);
    }

    // An agent that calls nothing is dialled for its servers' prompts alone; one that also enabled a
    // feature or opted into outposts would be configured for something it never does, so it is
    // refused where it was written rather than built quietly without either.
    [Fact]
    public void ForAgent_AnAgentWithNoTools_IsProjectedSo()
    {
        Project(_agentDefinition with { NoTools = true, EnabledFeatures = [] }).NoTools.ShouldBeTrue();
        AgentSpec().NoTools.ShouldBeFalse();
    }

    [Theory]
    [InlineData("memory", false)]
    [InlineData(null, true)]
    public void ForAgent_AnAgentWithNoToolsThatEnablesFeaturesOrOutposts_IsRefused(string? feature, bool outposts)
    {
        var definition = _agentDefinition with
        {
            NoTools = true,
            EnabledFeatures = feature is null ? [] : [feature],
            UsesOutposts = outposts
        };

        Should.Throw<InvalidOperationException>(() => Project(definition)).Message.ShouldContain("'jack'");
    }

    private static AgentSpec Project(AgentDefinition definition) => AgentSpecProjection.ForAgent(
        definition, new AgentKey("conv-1", "jack"), "fran", _openRouter, _patchable, lemonadeHostAddress: null,
        _credentials, new DeploymentEndpoints(definition.McpServerEndpoints), logger: null);

    // The session id is what OpenRouter sticks a prompt cache to, so two spawns of the same
    // subagent definition must not land on one.
    [Fact]
    public void ForSubAgent_TwoSpawns_GetDistinctRoutingSessionIds()
    {
        SubAgentSpec().RoutingSessionId.ShouldNotBe(SubAgentSpec().RoutingSessionId);
    }

    // A voice conversation ends minutes after its last words, so a session per conversation lands
    // each wake on whichever provider ranks first, whose cache has never seen the prompt. An agent
    // that shares its session keeps one provider for all of its household's conversations — for a
    // window, renewed on the clock, because OpenRouter keeps a session on its provider for as long as
    // a request arrives within the hour, and a busy household would never be routed afresh.
    [Fact]
    public void ForAgent_AnAgentSharingItsRoutingSession_GivesItsHouseholdOnePerWindow()
    {
        var shared = _agentDefinition with { SharedRoutingSessionMinutes = 30 };
        var opening = DateTimeOffset.Parse("2026-11-18T10:00:00Z");

        var first = ProjectIn(shared, "conv-1", "home", opening).RoutingSessionId;

        first.ShouldStartWith("jack:household:home:");
        ProjectIn(shared, "conv-2", "home", opening.AddMinutes(29)).RoutingSessionId.ShouldBe(first);
        ProjectIn(shared, "conv-3", "home", opening.AddMinutes(30)).RoutingSessionId.ShouldNotBe(first);
        ProjectIn(shared, "conv-1", "elsewhere", opening).RoutingSessionId
            .ShouldStartWith("jack:household:elsewhere:");
        ProjectIn(_agentDefinition, "conv-2", "home", opening).RoutingSessionId.ShouldBe("jack:conv-2");
    }

    // A side chat's line begins with the main chat's, so the cached prompt is the main chat's session's.
    [Fact]
    public void ForAgent_ASideChat_IsRoutedAsTheMainChatIs()
    {
        var now = DateTimeOffset.Parse("2026-11-18T10:00:00Z");

        ProjectIn(_agentDefinition, "side", "home", now, beside: "main").RoutingSessionId
            .ShouldBe(ProjectIn(_agentDefinition, "main", "home", now).RoutingSessionId);
    }

    // Its main chat's messages are read from the history that one's own agent keeps.
    [Fact]
    public void ForAgent_ASideChat_ReadsTheHistoryItsMainChatKeeps()
    {
        var now = DateTimeOffset.Parse("2026-11-18T10:00:00Z");
        var main = ProjectIn(_agentDefinition, "main", "home", now);

        main.MainChat.ShouldBeNull();
        ProjectIn(_agentDefinition, "side", "home", now, beside: "main").MainChat.ToString().ShouldBe(main.OwnHistory);
    }

    private static AgentSpec ProjectIn(
        AgentDefinition definition, string conversationId, string tenantId, DateTimeOffset now, string? beside = null) =>
        AgentSpecProjection.ForAgent(
            definition, new AgentKey(conversationId, "jack"), "fran", _openRouter, _patchable,
            lemonadeHostAddress: null, _credentials, new DeploymentEndpoints(definition.McpServerEndpoints),
            logger: null, tenantId: tenantId, clock: new FakeTimeProvider(now), besideConversationId: beside);

    private static object?[] Row(
        string field, Func<AgentSpec, object?> read, object? forAgent, object? forSubAgent) =>
        [field, read, forAgent, forSubAgent];

    private static string WithoutSpawnId(string routingSessionId) =>
        Regex.Replace(routingSessionId, "(?<=^subagent-[^:]{1,64}:)[0-9a-f]{32}$", "<spawn>");
}