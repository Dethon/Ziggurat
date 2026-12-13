using Domain.Agents;
using Domain.DTOs;
using Domain.DTOs.Household;
using Domain.Prompts;
using Shouldly;

namespace Tests.Unit.Domain.Agents;

// A household's agents as its turns run them (seam 3): each entry of its agents section a shipped
// template given the household's name and instructions for it, or a definition seeded for it; the
// household's language for an agent that pins none; its features withholding the shared servers and
// the domain features it turned off.
public class HouseholdAgentsTests
{
    private static readonly SharedServers _shared = new()
    {
        Scheduling = "http://mcp-scheduling:8080/mcp",
        Timers = "http://mcp-timers:8080/mcp",
        Sugary = "http://mcp-sugary:8080/mcp",
        Idealista = "http://mcp-idealista:8080/mcp",
        Apps = "http://mcp-apps:8080/mcp"
    };

    [Fact]
    public void ATemplateEntry_IsTheTemplate_UnderTheHouseholdsIdNameAndInstructions()
    {
        var household = Household(new AgentsSection
        {
            DefaultAgent = "ana",
            Agents = [new HouseholdAgent { Id = "ana", Template = "jonas", Name = "Ana", CustomInstructions = "Rhyme." }]
        });

        var ana = HouseholdAgents.Of(household, _shared).Agents.ShouldHaveSingleItem();

        ana.Id.ShouldBe("ana");
        ana.Name.ShouldBe("Ana");
        ana.CustomInstructions.ShouldBe("Rhyme.");
        ana.Model.ShouldBe(AgentTemplates.Named("jonas")!.Model);
        ana.Description.ShouldBe(AgentTemplates.Named("jonas")!.Description);
    }

    // The voice template's shared routing session reaches a household's agent made from it, under
    // whatever id the household gave it, so every household's wakes keep their provider's cache.
    [Fact]
    public void AVoiceTemplateEntry_KeepsTheTemplatesSharedRoutingSession()
    {
        var household = Household(new AgentsSection
        {
            DefaultAgent = "jonas",
            Agents =
            [
                new HouseholdAgent { Id = "jonas", Template = "jonas", Name = "Jonas" },
                new HouseholdAgent { Id = "nabu-2", Template = AgentTemplates.Nabu, Name = "Casa" }
            ]
        });

        var agents = HouseholdAgents.Of(household, _shared);

        agents.Find("nabu-2")!.SharedRoutingSessionMinutes.ShouldBe(30);
        agents.Find("jonas")!.SharedRoutingSessionMinutes.ShouldBeNull();
    }

    [Fact]
    public void AHouseholdWhoseSectionNamesNoAgent_HasTheTwoTemplates_AndJonasAnswersByDefault()
    {
        var agents = HouseholdAgents.Of(Household(new AgentsSection()), _shared);

        agents.Agents.Select(a => (a.Id, a.Name)).ShouldBe([("jonas", "Jonas"), ("sugary", "Sugary")]);
        agents.DefaultAgent.ShouldBe("jonas");
        agents.Agents.Single(a => a.Id == "sugary").NoTools.ShouldBeTrue();
    }

    // The home's own agents are seeded whole, and run as they were defined.
    [Fact]
    public void ADefinitionEntry_IsItsDefinition()
    {
        var jack = new AgentDefinition
        {
            Id = "jack", Name = "Jack", Model = "m", McpServerEndpoints = ["library", "websearch"],
            EnabledFeatures = ["filesystem.read"]
        };

        var agents = HouseholdAgents.Of(Household(new AgentsSection
        {
            DefaultAgent = "jack", Agents = [new HouseholdAgent { Id = "jack", Definition = jack }]
        }), _shared);

        var built = agents.Agents.ShouldHaveSingleItem();
        built.McpServerEndpoints.ShouldBe(["library", "websearch"]);
        built.EnabledFeatures.ShouldBe(["filesystem.read"]);
    }

    [Fact]
    public void TheHouseholdsLanguage_IsEveryAgentsThatPinsNone()
    {
        var nabu = new AgentDefinition { Id = "nabu", Name = "Nabu", Model = "m", McpServerEndpoints = [], Language = "es" };
        var jack = new AgentDefinition { Id = "jack", Name = "Jack", Model = "m", McpServerEndpoints = [] };

        var agents = HouseholdAgents.Of(Household(
            new AgentsSection
            {
                Agents = [new HouseholdAgent { Id = "nabu", Definition = nabu }, new HouseholdAgent { Id = "jack", Definition = jack }]
            },
            settings: new HouseholdSettings { Name = "Casa", TimeZone = "Europe/Paris", Language = "fr" }), _shared);

        agents.Find("nabu")!.Language.ShouldBe("es");
        agents.Find("jack")!.Language.ShouldBe("fr");
        agents.TimeZone.ShouldBe("Europe/Paris");
    }

    [Fact]
    public void AFeatureTurnedOff_WithholdsItsSharedServer_AndMemoryAndWorkers()
    {
        var agents = HouseholdAgents.Of(Household(
            new AgentsSection(),
            features: new FeaturesSection { Scheduling = false, Idealista = false, Memory = false, Workers = false }), _shared);

        var jonas = agents.Find("jonas")!;
        jonas.McpServerEndpoints.ShouldBe(["http://mcp-timers:8080/mcp", "http://mcp-sugary:8080/mcp", "vault", "sandbox", "websearch", "homeassistant", "library", "printer"]);
        jonas.EnabledFeatures.ShouldBe(["filesystem"]);
        agents.WithheldServers.ShouldBe(["http://mcp-scheduling:8080/mcp", "http://mcp-idealista:8080/mcp", "http://mcp-apps:8080/mcp"]);
    }

    // The apps server spends the deployment's shared storage and browser, so the operator turns it on
    // household by household: a household that never said is off, and its agents never reach it.
    [Fact]
    public void TheAppsServer_IsWithheldUntilTheAppsFeatureIsOn()
    {
        var off = HouseholdAgents.Of(Household(new AgentsSection()), _shared);
        var on = HouseholdAgents.Of(Household(new AgentsSection(), features: new FeaturesSection { Apps = true }), _shared);

        off.Find("jonas")!.McpServerEndpoints.ShouldNotContain(_shared.Apps);
        off.WithheldServers.ShouldContain(_shared.Apps);
        on.Find("jonas")!.McpServerEndpoints.ShouldContain(_shared.Apps);
        on.WithheldServers.ShouldNotContain(_shared.Apps);
    }

    // A person's own agent is offered what the household offers its own.
    [Fact]
    public void APersonsOwnAgent_IsOfferedWhatTheHouseholdOffers()
    {
        var agents = HouseholdAgents.Of(Household(new AgentsSection(), features: new FeaturesSection { Idealista = false }), _shared);
        var custom = new AgentDefinition
        {
            Id = "custom-1", Name = "Mine", Model = "m",
            McpServerEndpoints = ["http://MCP-IDEALISTA:8080/mcp", "vault"], EnabledFeatures = ["memory"]
        };

        var offered = agents.Offered(custom);

        offered.McpServerEndpoints.ShouldBe(["vault"]);
        offered.EnabledFeatures.ShouldBe(["memory"]);
    }

    // A template names the compose hosts the deployment runs its shared servers at; one that runs none
    // of them dials none. Its household's own servers are named by name, and each turn decides them.
    [Fact]
    public void ATemplate_ReachesOnlyTheSharedServersTheDeploymentRuns()
    {
        var jonas = HouseholdAgents.Of(Household(new AgentsSection(), ownServers: ["voice"]), new SharedServers { Timers = "http://mcp-timers:8080/mcp" })
            .Find("jonas")!;

        jonas.McpServerEndpoints.ShouldBe(["http://mcp-timers:8080/mcp", "vault", "sandbox", "websearch", "homeassistant", "library", "printer"]);
    }

    // A countdown rings on the household's satellites, and a household that set up no voice server has
    // none: its agents reach no timers, and a countdown it asks for is a scheduled task that tells the
    // person instead (scheduling_prompt). The home's servers are all its own, so it keeps them.
    [Theory]
    [InlineData(false, new string[0], false)]
    [InlineData(false, new[] { "voice" }, true)]
    [InlineData(true, new string[0], true)]
    public void TheTimers_AreReachedOnlyWhereAVoiceServerIsSetUp(bool home, string[] ownServers, bool reached)
    {
        var household = Household(new AgentsSection(), ownServers: ownServers) with { IsHome = home };

        var agents = HouseholdAgents.Of(household, _shared);

        agents.Find("jonas")!.McpServerEndpoints.Contains(_shared.Timers!).ShouldBe(reached);
        agents.WithheldServers.Contains(_shared.Timers!).ShouldBe(!reached);
    }

    [Fact]
    public void AnEntryNamingATemplateNotShipped_IsLeftOut_AndSaidSo()
    {
        var agents = HouseholdAgents.Of(Household(new AgentsSection
        {
            Agents =
            [
                new HouseholdAgent { Id = "ana", Template = "jonas", Name = "Ana" },
                new HouseholdAgent { Id = "old", Template = "retired", Name = "Old" }
            ]
        }), _shared);

        agents.Agents.Select(a => a.Id).ShouldBe(["ana"]);
        agents.Problems.ShouldHaveSingleItem().ShouldContain("retired");
    }

    // Which of the own servers an agent names its household never set up, asked at each turn: every
    // one it holds no live credential for, each once, whatever agent names it — a renamed one, a
    // second one from the template — and beside the shared servers its features withhold.
    [Fact]
    public void NotSetUp_IsEveryOwnServerNamedThatTheHouseholdHoldsNoCredentialFor()
    {
        var agents = HouseholdAgents.Of(Household(
            new AgentsSection
            {
                Agents =
                [
                    new HouseholdAgent { Id = "ana", Template = "jonas", Name = "Ana" },
                    new HouseholdAgent { Id = "jonas-2", Template = "jonas", Name = "Jonas Two" },
                    new HouseholdAgent { Id = "sugary", Template = "sugary", Name = "Sugary" }
                ]
            },
            features: new FeaturesSection { Scheduling = false, Idealista = true, Apps = true },
            ownServers: ["vault", "printer", "voice"]), _shared);

        var named = agents.Agents.SelectMany(a => a.McpServerEndpoints).ToList();

        agents.NotSetUp(named).ShouldBe(["sandbox", "websearch", "homeassistant", "library"]);
        agents.NotSetUp(agents.Find("sugary")!.McpServerEndpoints).ShouldBeEmpty();
        agents.WithheldServers.ShouldBe(["http://mcp-scheduling:8080/mcp"]);
    }

    // The home's every server is its own, and agents a stack names in code reach whatever it hosts.
    [Fact]
    public void NotSetUp_ForTheHome_OrAgentsNoHouseholdGave_IsNone()
    {
        var home = HouseholdAgents.Of(Household(new AgentsSection(), ownServers: null) with { IsHome = true }, _shared);

        home.NotSetUp(["vault", "homeassistant"]).ShouldBeEmpty();
        HouseholdAgents.Fixed([]).NotSetUp(["vault"]).ShouldBeEmpty();
    }

    // A household's voice turns go to one agent of its: the one its owner marked, whatever template it
    // was made from — a Jonas answers aloud as well as a Nabu does.
    [Fact]
    public void TheVoiceAgent_IsTheOneTheOwnerMarked()
    {
        var agents = HouseholdAgents.Of(Household(new AgentsSection
        {
            DefaultAgent = "jonas",
            VoiceAgent = "jonas",
            Agents =
            [
                new HouseholdAgent { Id = "jonas", Template = "jonas", Name = "Jonas" },
                new HouseholdAgent { Id = "nabu", Template = "nabu", Name = "Luna" }
            ]
        }), _shared);

        agents.VoiceAgent.ShouldBe("jonas");
    }

    // Marked none, it is the household's agent made from the voice template, the first if it has two;
    // the home's seeded Nabu, which names no template, by its id.
    [Theory]
    [InlineData("nabu-2", "nabu-2")]
    [InlineData(null, "nabu")]
    public void TheVoiceAgent_MarkedNone_IsTheAgentOfTheVoiceTemplate(string? templated, string expected)
    {
        HouseholdAgent[] entries = templated is null
            ?
            [
                new HouseholdAgent { Id = "jonas", Template = "jonas", Name = "Jonas" },
                new HouseholdAgent { Id = "nabu", Definition = new AgentDefinition { Id = "nabu", Name = "Nabu", Model = "m", McpServerEndpoints = [] } }
            ]
            :
            [
                new HouseholdAgent { Id = "jonas", Template = "jonas", Name = "Jonas" },
                new HouseholdAgent { Id = templated, Template = "nabu", Name = "Luna" },
                new HouseholdAgent { Id = "nabu-3", Template = "nabu", Name = "Sol" }
            ];

        HouseholdAgents.Of(Household(new AgentsSection { DefaultAgent = "jonas", Agents = entries }), _shared)
            .VoiceAgent.ShouldBe(expected);
    }

    // A household with none answers aloud by nobody: its voice turns name the voice template's id, which
    // it has no agent by, and are refused with the way to set one up.
    [Fact]
    public void TheVoiceAgent_OfAHouseholdWithNone_IsTheVoiceTemplatesId()
    {
        HouseholdAgents.Of(Household(new AgentsSection()), _shared).VoiceAgent.ShouldBe(AgentTemplates.Nabu);
    }

    [Fact]
    public void AVoiceAgentNamedThatIsNoneOfTheHouseholds_IsRefused()
    {
        HouseholdSections.AgentsSchema.Problems(HouseholdSections.AgentsSchema.Write(new AgentsSection
        {
            DefaultAgent = "jonas",
            VoiceAgent = "ghost",
            Agents = [new HouseholdAgent { Id = "jonas", Template = "jonas", Name = "Jonas" }]
        })).ShouldContain("the voice agent ghost is none of the household's agents");
    }

    // What a conversation's agent was built from, as a turn asks it again: the same configuration read
    // twice is the same, and a feature turned off, an agent's instructions or its name changed, the
    // household's zone or its key is not. An agent the household does not define has none.
    [Fact]
    public void WhatAnAgentIsBuiltFrom_ChangesWithItsDefinitionZoneAndKey_AndOnlyWithThose()
    {
        AgentsSection section(string instructions = "Rhyme.", string name = "Ana") => new()
        {
            DefaultAgent = "ana",
            Agents = [new HouseholdAgent { Id = "ana", Template = "jonas", Name = name, CustomInstructions = instructions }]
        };
        AgentAsBuilt? of(AgentHouseholdConfig config) => HouseholdAgents.Of(config, _shared).AsBuilt("ana");
        var built = of(Household(section()));

        built.ShouldNotBeNull();
        of(Household(section())).ShouldBe(built);
        of(Household(section(instructions: "Sign every reply."))).ShouldNotBe(built);
        of(Household(section(name: "Anita"))).ShouldNotBe(built);
        of(Household(section(), features: new FeaturesSection { Idealista = true, Timers = false })).ShouldNotBe(built);
        of(Household(section(), features: new FeaturesSection { Idealista = true, Memory = false })).ShouldNotBe(built);
        of(Household(section(), settings: new HouseholdSettings { Name = "Casa", TimeZone = "America/New_York" })).ShouldNotBe(built);
        of(Household(section()) with { OpenRouterApiKey = "sk-or-a" }).ShouldNotBe(of(Household(section()) with { OpenRouterApiKey = "sk-or-b" }));
        of(Household(section()) with { OpenRouterApiKey = "sk-or-a" }).ShouldBe(of(Household(section()) with { OpenRouterApiKey = "sk-or-a" }));
        // The routing client is built with the household's box, so a box added, moved or removed is a
        // rebuild too.
        of(Household(section()) with { Lemonade = new LemonadeBox("https://box.example.org/api/v1", "k") }).ShouldNotBe(built);
        of(Household(section()) with { Lemonade = new LemonadeBox("https://box.example.org/api/v1", "k") })
            .ShouldBe(of(Household(section()) with { Lemonade = new LemonadeBox("https://box.example.org/api/v1", "k") }));
        // As is a ChatGPT plan connected, or another one signed in to: it is who pays and what may be picked.
        AgentAsBuilt? onPlan(string? connection) => of(Household(section()) with
        {
            IsHome = true,
            ChatGptPlan = connection is null ? null : new ChatGptPlan(connection, [new("gpt-6-luna")])
        });
        onPlan("a").ShouldNotBe(onPlan(null));
        onPlan("a").ShouldNotBe(onPlan("b"));
        onPlan("a").ShouldBe(onPlan("a"));
        HouseholdAgents.Of(Household(section()), _shared).AsBuilt("someone-elses").ShouldBeNull();
    }

    // A plan pays beside whatever key there is, and never stands in for another household's missing one:
    // a payer with no key is sent on the deployment's, which is the home's alone.
    [Theory]
    [InlineData(true, null, true, false)]
    [InlineData(true, "sk-or-a", true, true)]
    [InlineData(false, "sk-or-a", true, true)]
    [InlineData(false, null, false, false)]
    public void APlan_PaysBesideTheKey_AndNeverForAHouseholdWithNone(bool home, string? key, bool pays, bool ownKey)
    {
        var plan = new ChatGptPlan("a", [new("gpt-6-luna")]);
        var household = Household(new AgentsSection()) with { IsHome = home, OpenRouterApiKey = key, ChatGptPlan = plan };

        var payer = HouseholdAgents.Of(household, _shared).Payer;

        (payer is not null).ShouldBe(pays);
        payer?.Plan.ShouldBe(plan);
        (payer?.Key is not null).ShouldBe(ownKey);
    }

    private static AgentHouseholdConfig Household(
        AgentsSection agents, HouseholdSettings? settings = null, FeaturesSection? features = null,
        IReadOnlyList<string>? ownServers = null) =>
        new("h1", IsHome: false,
            settings ?? new HouseholdSettings { Name = "Casa", TimeZone = "Europe/Madrid" },
            agents,
            features ?? new FeaturesSection { Idealista = true },
            new SpacesSection(),
            OpenRouterApiKey: null,
            // A household with a voice server unless a test says otherwise: one without reaches no timers.
            OwnServers: ownServers ?? ["voice"]);
}