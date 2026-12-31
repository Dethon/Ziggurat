using System.Reflection;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Apps;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Tunnel;
using Domain.Prompts;
using Domain.Tools.FileSystem;
using global::Agent.Modules;
using global::Agent.Settings;
using Infrastructure.Agents;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Tests.Integration.McpServers;
using Tests.Unit.Deployment;

namespace Tests.Unit.Agent;

// Guards the appsettings -> definition -> prompt chain, and the cross-key rules that break a
// turn outright. The agents are the home household's own now, seeded by the household migration
// (HouseholdMigration/Home/agents.json, read here as the accounts service reads an agents section);
// the settings file keeps the worker profiles, the channel defaults and the shared servers. Deliberately not the values the file happens to carry: reading a value back
// off the same file only fails when someone changes it on purpose, and then the test is edited
// to match -- friction, never a defect caught. What is left is the wiring that fails silently
// and the couplings no single reader would spot.
public class AgentAppSettingsTests
{
    // Two contracts for the same thing is how the drift got in: a relative rule sitting beside
    // the absolute one lets a short transcript surrounded by English resolve to English. The rule
    // it used to sit in is now a typed section, and this is the chain that puts it in front of the
    // model: the agent names the section, and the section carries no competing rule.
    [Fact]
    public void VoiceRules_Nabu_SelectsThemAndTheyCarryNoCompetingRelativeLanguageRule()
    {
        HomeAgents.Definition("nabu").PromptSections.ShouldContain(VoicePrompt.Name);

        VoicePrompt.Instructions.ShouldNotContain("the language the user spoke");
    }

    // One of the few values worth reading back off the file, because it is a rule rather than a
    // setting: an agent that exists to search for downloads has no business reaching a person's
    // laptop, and the opt-in is what keeps a machine appearing on the network from widening what
    // any agent can touch. Turning it on for the download assistant would be a decision, and a
    // decision is what this is here to make somebody state.
    [Fact]
    public void Outposts_TheDownloadAssistant_IsNotOptedIn()
    {
        HomeAgents.Definition("jack").UsesOutposts.ShouldBeFalse();
    }

    // The other half of the same rule, and the delegation path the deployment actually uses: both
    // agents that enable subagents are opted in, so the worker saying yes too is what makes a
    // delegated task reach the machines its parent can already reach.
    [Fact]
    public void Outposts_TheWorkerSubAgent_IsOptedIn()
    {
        BoundSubAgents().Single(a => a.Id == "jonas-worker").UsesOutposts.ShouldBeTrue();
    }

    // An omitted flag means no at either level, which is the whole point of both defaulting to
    // false — a profile added without thinking about machines reaches none of them.
    [Fact]
    public void Bind_ASubAgentDeclaringNoOptIn_ReachesNoOutposts()
    {
        var settings = BindSettings(
            ("subAgents:0:id", "worker"),
            ("subAgents:0:name", "Worker"),
            ("subAgents:0:mcpServerEndpoints:0", "http://localhost"));

        settings.SubAgents.Single().UsesOutposts.ShouldBeFalse();
    }

    // The rest of the chain: appsettings -> AgentDefinition -> system prompt. Every hop binds by
    // convention, so a renamed or dropped key fails nothing at build time -- the agent just
    // quietly goes back to inferring its language from an all-English request.
    [Fact]
    public void Language_Nabu_ReachesTheSystemPromptAsItsLastSection()
    {
        var nabu = HomeAgents.Definition("nabu");
        nabu.Language.ShouldBe("es");

        PromptComposer.Compose(new PromptContext
        {
            AgentId = nabu.Id,
            Name = nabu.Name,
            Description = nabu.Description,
            CustomInstructions = nabu.CustomInstructions,
            Language = nabu.Language,
            Now = DateTimeOffset.UnixEpoch
        })
            .Text
            .ShouldEndWith(LanguagePrompt.Build("es")!);
    }

    // "The same toolset as Jonas" is a promise the parent delegates on: the worker's profile names every
    // server the jonas template does, and which of them a given worker reaches is its parent's list
    // (AgentSpecProjection.ForSubAgent). The profile once left the apps server out, and Jonas, asked to
    // fix a built app, sent three workers to audit files none of them had a mount for (2026-12-09).
    [Fact]
    public void TheWorker_NamesEveryServerTheJonasTemplateNames()
    {
        BoundSubAgents().Single(a => a.Id == "jonas-worker").McpServerEndpoints
            .ShouldBe(AgentTemplates.Named(AgentTemplates.Jonas)!.McpServerEndpoints, ignoreOrder: true);
    }

    // The failure in this file's territory that nobody would notice. Configuration binds by naming
    // convention and nothing sets ErrorOnUnknownConfiguration, so renaming a property on
    // AgentDefinition leaves its JSON key silently ignored -- no error, no warning, the agent just
    // quietly runs on the default. Walking every declared key covers keys added later too, and
    // says nothing about which values they hold.
    [Fact]
    public void Binding_EveryKeyDeclaredInAppSettings_ReachesItsDefinition()
    {
        var subAgents = BoundSubAgents();

        var severed = Declared("subAgents", id => subAgents.Single(a => a.Id == id))
            .Where(binding => binding.Bound is null)
            .Select(binding => binding.Path)
            .ToList();

        severed.ShouldBeEmpty();
    }

    // A household's agents are its configuration's: the file that used to carry them carries none,
    // so nothing in it can disagree with what a household runs.
    [Fact]
    public void TheSettingsFile_CarriesNoAgentDefinitions()
    {
        Root()["agents"].ShouldBeNull();
        Root()["agentDefaults"]!["fallback"].ShouldBeNull();
    }

    // The migration exists to remove the dual-idiom problem; a pasted suffix would bring it back.
    [Fact]
    public void Model_NoAgent_CarriesARoutingSuffix()
    {
        var models = HomeAgents.Definitions().Concat(AgentTemplates.All).Select(a => a.Model);

        models.ShouldAllBe(m => !m.Contains(":nitro") && !m.Contains(":floor"));
    }

    // Jonas answers on Mistral's model, which Mistral alone serves; the list is for DeepSeek, which
    // jonas ran when each of these was found and a person may still pick for a conversation: an
    // agent's routing covers every request, a picked model's too.
    // Relace serves DeepSeek and garbles a photograph on the way in: pinned to it, a plate of
    // courgette and pizza came back as a blank page watermarked "diet", "diciembre", a tortilla —
    // seven of eight, where every other provider read it (2026-10-18). Balanced routing reached it
    // often enough that jonas file_read and cropped photos it had been sent, looking for a picture
    // it never got. Ignored rather than routed around with `sort`/`order`, so routing stays balanced.
    // Morph serves it too, nabu's model still, and loses a tool argument mid-flow: after the first
    // web_action of a form it answers the next ones with the element's ref moved to endRef or left
    // out (pinned to it, 3 of 12 second calls kept it; DeepInfra 12 of 12), so the browser refuses
    // and the model retries to its ceiling. Four web scenarios went 0/4 on it (2026-10-19). Ignored
    // the same way, by both agents: nabu's throughput sort would otherwise prefer it.
    // Open-inference answers DeepSeek in another model's voice ("Thinking Process: 1. Analyze
    // the Request") and, deep in a long app build, takes the screenshots its own file_reads returned
    // for the person's: replaying a relatos round on it blamed the person 2 of 2, DeepInfra 0 of 2,
    // and every other provider wrote the model's own terse reasoning (2026-11-27).
    // Tenstorrent refuses a request carrying more than ten images ("Too many images: at most 10 per
    // request"), and a build keeps every screenshot it read in view, so each such round fell back to a
    // provider with a cold cache (2026-11-27).
    [Fact]
    public void Jonas_IgnoresTheProvidersThatGarblePhotographsDropToolArgumentsLoseTheThreadOrCapImages()
    {
        Ignored("jonas").ShouldBe(["relace", "morph", "open-inference", "tenstorrent"]);
    }

    [Fact]
    public void Nabu_IgnoresTheProviderThatDropsToolArguments()
    {
        Ignored("nabu").ShouldBe(["morph"]);
    }

    private static List<string>? Ignored(string agentId) =>
        HomeAgents.Definition(agentId).ProviderRouting?.Ignore?.ToList();

    // A worker paused while a command runs waits for it: cut sooner than the sandbox itself would end one, a
    // long test run its parent allowed would be thrown away at every pause.
    [Fact]
    public void AWorkersStepUnderWay_OutlastsTheLongestCommandASandboxRuns()
    {
        var sandbox = JsonNode.Parse(File.ReadAllText(
            Path.Combine(McpServerRegistrations.RepoRoot, "McpServerSandbox", "appsettings.json")))!;
        var longest = TimeSpan.FromSeconds(sandbox["MaxTimeoutSeconds"]!.GetValue<int>());

        BoundSubAgents().ShouldAllBe(profile => profile.MaxStep >= longest && profile.PauseAfter <= profile.MaxPauseAfter);
    }

    // A worker runs its parent's model, served by whoever serves its parent. A key naming either
    // here would bind to nothing and read as a setting that works.
    [Fact]
    public void SubAgents_NameNoModelAndNoRoutingOfTheirOwn()
    {
        var declared = Root()["subAgents"]!.AsArray()
            .SelectMany(a => a!.AsObject().Select(key => key.Key));

        declared.ShouldNotContain("model");
        declared.ShouldNotContain("providerRouting");
    }

    // The feature ships off. An address is the one thing that turns it on, and a deployment
    // without a local box must see no lemon entries, no probes and no warnings.
    [Fact]
    public void LemonadeChat_ShipsWithAnEmptyAddress()
    {
        BoundConfig().GetSection("lemonadeChat").Get<LemonadeChatConfiguration>()!.ApiUrl.ShouldBe("");
    }

    // A local model prefills a long prompt for minutes before its first word: the box is waited on for
    // longer than a hosted model, and no longer than the forwarders on the way to a
    // household's box keep a silent stream open (ForwarderApp, TunnelForwarder: thirty minutes).
    [Fact]
    public void LemonadeChat_WaitsOnTheBoxForHalfAnHour()
    {
        BoundConfig().GetSection("lemonadeChat").Get<LemonadeChatConfiguration>()!.AnswerTimeout
            .ShouldBe(TimeSpan.FromMinutes(30));
    }

    // A channel is sent the model's reasoning unless its endpoint says it shows none: a channel
    // nobody declared keeps what every channel had before the key existed.
    [Fact]
    public void Bind_ShowsReasoning_IsOnUnlessAnEndpointSaysOtherwise()
    {
        var settings = BindSettings(
            ("channelEndpoints:0:channelId", "voice"),
            ("channelEndpoints:0:endpoint", "voice"),
            ("channelEndpoints:0:showsReasoning", "false"),
            ("channelEndpoints:1:channelId", "signalr"),
            ("channelEndpoints:1:endpoint", "http://mcp-channel-signalr:8080/mcp"));

        settings.ChannelEndpoints.Select(e => (e.ChannelId, e.ShowsReasoning))
            .ShouldBe([("voice", false), ("signalr", true)]);
    }

    // Tool calls go only where a channel says it takes them, since a channel server that does not know
    // those kinds of reply refuses them. As shipped the chat client draws calls and their answers;
    // Telegram and voice take the calls alone, as where what was said before one ends.
    [Fact]
    public void Bind_ShowsToolCalls_IsOffUnlessAnEndpointSaysOtherwise_AndTheChatClientTelegramAndVoiceDo()
    {
        var settings = BindSettings(
            ("channelEndpoints:0:channelId", "telegram"),
            ("channelEndpoints:0:endpoint", "http://mcp-channel-telegram:8080/mcp"));

        settings.ChannelEndpoints.ShouldHaveSingleItem().ShowsToolCalls.ShouldBeFalse();
        var shipped = BoundConfig().GetSection("channelEndpoints").Get<ChannelEndpoint[]>()!;
        shipped.Where(e => e.ShowsToolCalls).Select(e => (e.ChannelId, e.ShowsToolResults ?? e.ShowsToolCalls))
            .ShouldBe([("signalr", true), ("telegram", false), ("voice", false)]);
    }

    // Who answers a message whose channel named no agent is configuration, in two halves: the
    // deployment's per channel here, the household's own default in its agents section. A channel
    // default naming an agent the home does not have routes the home's messages nowhere, and the
    // Sugary app's must name an agent every new household has as well, the Sugary template's. Voice has
    // none: a satellite's turn goes to its household's voice agent, which for the home is its Nabu.
    [Fact]
    public void AgentDefaults_EveryChannelDefault_NamesOneOfTheHomesAgents()
    {
        var defaults = BoundConfig().GetSection("agentDefaults").Get<AgentDefaults>()!;
        var home = HomeAgents.Section();

        defaults.ByChannel.Values.ShouldAllBe(id => home.Agents.Any(a => a.Id == id));
        home.Agents.ShouldContain(a => a.Id == home.DefaultAgent);
        HouseholdAgents.Starting.Select(a => a.Id).ShouldContain(defaults.For("sugary")!);
        defaults.For("voice").ShouldBeNull();
        HouseholdAgents.VoiceAgentOf(home).ShouldBe(AgentTemplates.Nabu);
    }

    // A feature turned off withholds its shared server by the address the agents dial it at, so each
    // is the address the home's agents and the templates name it by.
    [Fact]
    public void SharedServers_AreTheAddressesTheAgentsDialThemAt()
    {
        var shared = BoundConfig().GetSection("sharedServers").Get<SharedServers>()!;
        var dialled = HomeAgents.Definitions().Concat(AgentTemplates.All)
            .SelectMany(a => a.McpServerEndpoints)
            .Where(e => !global::Domain.DTOs.Tunnel.TunnelCredentialProtocol.IsServerName(e))
            .Distinct()
            .ToList();

        shared.All.ShouldBe(dialled, ignoreOrder: true);
        shared.Apps.ShouldBe("http://mcp-apps:8080/mcp", "the apps feature withholds it by this address");
    }

    // A built app's manifest declares a shared server by its key here (`asks`: `sugary`, `apps`, …), so each
    // server's name is the key it is configured under, never its host and port. One kept from apps has none.
    [Fact]
    public void ASharedServersName_IsItsKeyInTheSettings()
    {
        var shared = BoundConfig().GetSection("sharedServers").Get<SharedServers>()!;
        var configured = Root()["sharedServers"]!.AsObject().Where(s => s.Key != "mail").ToList();

        shared.KeptFromApps.ShouldBe([Root()["sharedServers"]!["mail"]!.GetValue<string>()]);
        configured.Select(s => shared.NameOf(s.Value!.GetValue<string>())).ShouldBe(configured.Select(s => s.Key));
    }

    // Her estimates run on an agent of their own that only estimates: the Sugary server is dialled
    // for the estimating words it serves, and nothing reaches the model to call — not her log, not a
    // skill, not memory to recall an old meal into a new estimate, not a worker. A turn that read
    // her log first cost three times as much and sometimes answered nothing (the first paid pass,
    // 2026-10-15). That is a rule about her health data and her bill, not a setting.
    [Fact]
    public void Sugary_DialsTheSugaryServerAloneForItsPrompt_AndCallsNothing()
    {
        foreach (var sugary in (AgentDefinition[])[HomeAgents.Definition("sugary"), AgentTemplates.Named("sugary")!])
        {
            sugary.McpServerEndpoints.ShouldBe(["http://mcp-sugary:8080/mcp"]);
            sugary.NoTools.ShouldBeTrue();
            sugary.EnabledFeatures.ShouldBeEmpty();
            sugary.WhitelistPatterns.ShouldBeEmpty();
            sugary.UsesOutposts.ShouldBeFalse();
        }
    }

    // Persistent reasoning is offered for the one model OpenAI gives it to, and is no effort of any other.
    [Fact]
    public void PersistentReasoning_IsAnEffortOfAstraAlone()
    {
        var settings = BoundConfig().Get<AgentSettings>()!;

        settings.PatchableModels.Where(m => m.Efforts is { Count: > 0 }).Select(m => (m.Id, string.Join(",", m.Efforts!)))
            .ShouldBe([("openai/gpt-6.3-astra", AgentConfigPatch.PersistentEffort)]);
    }

    // Her log is Jonas's to read, beside the glucose history /ha serves, so a meal can be lined up
    // with what her glucose did after it. Dialling the server is not consuming its channel: the
    // estimates it sends stay routed to sugary, whoever else reads the mount.
    [Fact]
    public void Jonas_DialsTheSugaryServerForHerLog_AndHerEstimatesStaySugarys()
    {
        var settings = BoundConfig().Get<AgentSettings>()!;
        var jonas = HomeAgents.Definition("jonas");

        jonas.McpServerEndpoints.ShouldContain("http://mcp-sugary:8080/mcp");
        jonas.McpServerEndpoints.ShouldContain("homeassistant");
        settings.AgentDefaults.For("sugary").ShouldBe("sugary");
    }

    // A household's server is named rather than addressed, and one no stack runs under that name is
    // never an error: it is offline, left out of the turn and named in its context. So a misspelt
    // name would only ever show as a context line. Every name the definitions and the channels give
    // is a server the repo has — the one the integration suites and the eval host in its place, by the
    // same name — and a server of the kind it is named as: tools for an agent, a channel for a channel.
    [Fact]
    public void EveryHouseholdServerTheDefinitionsName_IsOneTheTestStacksHostInItsPlace()
    {
        var hosted = McpServerRegistrations.All.ToDictionary(row => row.Id, row => row.Role);
        McpServerRole[] tools = [McpServerRole.Tool, McpServerRole.DualRole];
        McpServerRole[] channels = [McpServerRole.Channel, McpServerRole.DualRole];

        var toolServers = ShippedAgentSettings.ToolServerNames();
        var channelServers = ShippedAgentSettings.ChannelServerNames();

        toolServers.ShouldNotBeEmpty();
        channelServers.ShouldNotBeEmpty();
        toolServers.Where(name => !hosted.TryGetValue(name, out var role) || !tools.Contains(role))
            .ShouldBeEmpty("an agent names a household server no stack hosts as a tool server");
        channelServers.Where(name => !hosted.TryGetValue(name, out var role) || !channels.Contains(role))
            .ShouldBeEmpty("a channel names a household server no stack hosts as a channel");
    }

    // The app's channel is connected, and a meal sent on it is answered by the agent that estimates:
    // left to the fallback it would be answered by the general assistant, in prose no schema reads.
    [Fact]
    public void TheSugaryChannel_IsConnectedAndAnsweredBySugary()
    {
        var settings = BoundConfig().Get<AgentSettings>()!;

        settings.AgentDefaults.For("sugary").ShouldBe("sugary");
        Root()["channelEndpoints"]!.AsArray()
            .Single(e => e!["channelId"]!.GetValue<string>() == "sugary")!["endpoint"]!.GetValue<string>()
            .ShouldBe("http://mcp-sugary:8080/mcp");
    }

    // A built app's asks come on the apps server's own channel, dialled at the address it already serves as
    // a shared server (as Sugary is both), under the id the viewer's `apps` assertion names — the agent holds
    // an ask's assertion to the channel it came on. No default answers it: an ask names its building agent.
    [Fact]
    public void TheAppsChannel_IsTheAppsServer_UnderTheAppsAssertionsChannel_WithNoDefaultAgent()
    {
        var settings = BoundConfig().Get<AgentSettings>()!;

        var apps = settings.ChannelEndpoints.Single(e => e.ChannelId == global::Domain.Security.AppChannels.Apps);
        apps.Endpoint.ShouldBe(Root()["sharedServers"]!["apps"]!.GetValue<string>());
        apps.Endpoint.ShouldBe("http://mcp-apps:8080/mcp");
        apps.AttachOnly.ShouldBeFalse();
        apps.HostsReviewCopies.ShouldBeFalse();
        settings.AgentDefaults.For(global::Domain.Security.AppChannels.Apps).ShouldBeNull();
    }

    // The accounts service names these channels when it asks what still fires at an agent (AgentHolders):
    // under another id the agent finds no connection, and no agent of a household with watches is ever removed.
    [Fact]
    public void TheChannelsThatKeepWatches_GoByTheIdsTheirWatchesAreAskedForUnder()
    {
        var endpoints = BoundConfig().Get<AgentSettings>()!.ChannelEndpoints;

        endpoints.ShouldContain(e => e.ChannelId == ChannelIds.Sugary);
        endpoints.Single(e => e.ChannelId == HouseholdServerNames.HomeAssistant).Endpoint.ShouldBe(HouseholdServerNames.HomeAssistant);
    }

    // The Sugary server refuses a photo for a model that cannot see one, and asks the catalogue about
    // the agent its turns are answered by. The message names no agent — routing is agentDefaults' —
    // so the server's setting is a second spelling of that route, and the two must not drift: asked
    // about any other agent, the refusal would judge the wrong model.
    [Fact]
    public void TheSugaryServer_AsksAboutTheAgentItsChannelIsRoutedTo()
    {
        var settings = BoundConfig().Get<AgentSettings>()!;
        var server = JsonNode.Parse(
            File.ReadAllText(Path.Combine(RepoRoot(), "McpServerSugary", "appsettings.json")))!;

        server["Agent"]!.GetValue<string>().ShouldBe(settings.AgentDefaults.For("sugary"));
    }

    // Her estimates are read back in WebChat. A review copy names no channel, so the deployment
    // declares the one that shows them: one, so a turn cannot be shown twice, and one that owns its
    // topics, since an attach-only channel has nothing to show a conversation in.
    [Fact]
    public void ReviewCopies_AreHostedByWebChatAlone()
    {
        var hosts = BoundConfig().Get<AgentSettings>()!.ChannelEndpoints.Where(e => e.HostsReviewCopies).ToList();

        var host = hosts.ShouldHaveSingleItem();
        host.ChannelId.ShouldBe("signalr");
        host.AttachOnly.ShouldBeFalse();
    }

    // The binder leaves a required member it found nothing for null, whatever the type says, and the
    // agent used to start anyway and fail on that member's first use, far from its name.
    [Fact]
    public void Bind_ARequiredSettingMissing_FailsAtStartupNamingIt()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["openRouter:apiKey"] = "key"
        }).Build();

        var settings = config.Get<AgentSettings>()!;

        var refused = Should.Throw<InvalidOperationException>(() =>
            new ServiceCollection().AddLogging().AddAgent(settings));

        refused.Message.ShouldContain("openRouter:apiUrl");
        refused.Message.ShouldContain("redis");
        refused.Message.ShouldNotContain("openRouter:apiKey");
    }

    private static AgentSettings BindSettings(params (string Key, string? Value)[] entries)
    {
        var config = new Dictionary<string, string?>
        {
            ["openRouter:apiUrl"] = "https://openrouter.ai/api/v1/",
            ["openRouter:apiKey"] = "key",
            ["redis:connectionString"] = "redis:6379"
        };
        foreach (var (key, value) in entries)
        {
            config[key] = value;
        }

        return new ConfigurationBuilder()
            .AddInMemoryCollection(config)
            .Build()
            .Get<AgentSettings>()!;
    }

    // A section whose property is renamed binds to nothing and the defaults run silently: the agent's
    // video reading once lost its settings to a rename. Every key the file holds must land somewhere,
    // except the sections read elsewhere: the host's own, and memory's (MemoryModule).
    [Fact]
    public void EveryKeyTheFileHolds_BindsToTheSettings()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(BoundConfig().AsEnumerable()
                .Where(entry => !_sectionsReadElsewhere.Any(section =>
                    entry.Key.Equals(section, StringComparison.OrdinalIgnoreCase)
                    || entry.Key.StartsWith(section + ":", StringComparison.OrdinalIgnoreCase))))
            .Build();

        Should.NotThrow(() => config.Get<AgentSettings>(options => options.ErrorOnUnknownConfiguration = true));
    }

    // A PDF read is sent whole for as long as it is in view, so one read must fit in every vendor's
    // bytes, or it is out of view on the send after it was read and the model never sees it. Its pages
    // must fit some vendor's: to the rest it is named as too long, with where its text can be had.
    [Fact]
    public void APdfRead_FitsInARequestsBudgets()
    {
        var settings = BoundConfig().Get<AgentSettings>()!;
        var limits = settings.Attachments.Limits;
        IReadOnlyList<MediaLimits> every = [limits, .. limits.ByVendor.Values, limits.OnChatGptPlan!];

        every.ShouldAllBe(most => settings.DocumentReading.MaxSourceBytes <= most.PictureBytes);
        settings.DocumentReading.MaxPages.ShouldBeLessThanOrEqualTo(every.Max(most => most.ReadDocumentPages));
    }

    // As a PDF read does: the most frames one read shows, at their largest, are in view for the send after it
    // whatever model reads them.
    [Fact]
    public void AVideoReadAsFrames_FitsInARequestsBudgets()
    {
        var settings = BoundConfig().Get<AgentSettings>()!;
        var limits = settings.Attachments.Limits;
        IReadOnlyList<MediaLimits> every = [limits, .. limits.ByVendor.Values, limits.OnChatGptPlan!];

        every.ShouldAllBe(most => settings.VideoReading.MaxFrames <= most.Pictures);
        every.ShouldAllBe(most => settings.VideoReading.MaxClipBytes <= most.PictureBytes);
        every.ShouldAllBe(most => settings.VideoReading.MaxFrameSize <= most.EdgeAmongMany);
    }

    // Measured 2026-12-23 through OpenRouter (.claude/rules/media-reading.md): what a vendor's hosts
    // were not seen to take is not asked of them. A field a vendor leaves out is the common one.
    [Fact]
    public void EachVendorsModels_AreHeldToWhatItsHostsTake()
    {
        var limits = BoundConfig().Get<AgentSettings>()!.Attachments.Limits;

        limits.For("anthropic/claude-haiku-5.5").ShouldBe(limits with
        {
            Pictures = 300,
            PictureBytes = 32L * 1024 * 1024,
            ReadDocumentPages = 250,
            OnePictureBytes = 10L * 1024 * 1024 / 4 * 3,
            ManyPictures = 20,
            EdgeAmongMany = 3000,
            ByVendor = limits.For("anthropic/any").ByVendor,
            OnChatGptPlan = null
        });
        limits.For("openai/gpt-6.3-astra").ShouldBe(limits with
        {
            Pictures = 300,
            PictureBytes = 32L * 1024 * 1024,
            ReadDocumentPages = 250,
            ByVendor = limits.For("openai/any").ByVendor,
            OnChatGptPlan = null
        });
        limits.For("openai/gpt-6.3-astra", onChatGptPlan: true).ShouldBe(limits with
        {
            Pictures = 1500,
            PictureBytes = 128L * 1024 * 1024,
            ReadDocumentPages = 250,
            ByVendor = limits.OnChatGptPlan!.ByVendor,
            OnChatGptPlan = null
        });
        limits.For("google/gemini-3.8-flash").ReadClipBytes.ShouldBe(limits.PictureBytes);
        limits.For("google/gemini-3.8-flash").PictureBytes.ShouldBe(20L * 1024 * 1024);
        limits.For("x-ai/grok-4.7").PictureBytes.ShouldBe(30L * 1024 * 1024);
        limits.For("mistralai/mistral-5-flash").ShouldBe(limits);
        limits.Pictures.ShouldBe(100);

        var config = InjectorModule.ModelConfigOf(BoundConfig().Get<AgentSettings>()!);
        config.MaxInlineImageBytesFor("anthropic/claude-haiku-5.5").ShouldBe(10L * 1024 * 1024 / 4 * 3);
        config.MaxInlineImageBytesFor("openai/gpt-6-luna").ShouldBe(config.MaxInlineImageBytes);
    }

    // Named, or a conversation on a plan has no sound at all; and one of the models offered, which are the
    // ones kept up to date.
    [Fact]
    public void AModelIsNamedToWriteSoundDown()
    {
        var settings = BoundConfig().Get<AgentSettings>()!;

        var listening = InjectorModule.ModelConfigOf(settings).SoundListening;

        listening.ShouldBe(new SoundListeningSettings { Model = "openai/gpt-6.3-astra", MaxOutputTokens = 8000, TimeoutSeconds = 120 });
        settings.PatchableModels.Select(m => m.Id).ShouldContain(listening.Model);
    }

    // An app's builder who misspells the model copies the one its refusal shows, and an app that names a model
    // nobody offers is answered on the agent's own, with a line in the log alone.
    [Fact]
    public void TheModelARefusedAppIsShown_IsOneOffered()
    {
        var problem = AppManifest.Parse("""{"name":"A","accentColor":"#abc","description":"B","model":"nameless"}""")
            .ShouldBeOfType<AppManifestParse.Refused>().Problems.ShouldHaveSingleItem();

        BoundConfig().Get<AgentSettings>()!.PatchableModels.ShouldContain(m => problem.Contains($"such as {m.Id}:"));
    }

    // The size each model's conversations are summarised at, read as the clients read it. Unset, or
    // written under a name nothing reads, a long conversation is sent whole on every request. Astra's is
    // its own; Grok's window is the common size itself (500,000 at OpenRouter, 2026-12-17), so at that
    // size the request that asks for the summary would be refused.
    [Fact]
    public void EveryModelOffered_IsSummarisedAtTheCommonSize_ButAstraAndGrok()
    {
        var settings = BoundConfig().Get<AgentSettings>()!;
        var config = InjectorModule.ModelConfigOf(settings);

        config.CompactAtTokensFor("a/model-nobody-configured").ShouldBe(500_000);
        settings.PatchableModels.Select(m => (m.Id, Size: config.CompactAtTokensFor(m.Id))).Where(m => m.Size != 500_000)
            .ShouldBe([("openai/gpt-6.3-astra", 250_000), ("x-ai/grok-4.7", 400_000)]);
        config.ContextTokensFor("a/model-nobody-configured", config.MaxContextTokens).ShouldBe(800_000);
        settings.PatchableModels.Select(m => (m.Id, Size: config.ContextTokensFor(m.Id, config.MaxContextTokens)))
            .Where(m => m.Size != 800_000).ShouldBe([("x-ai/grok-4.7", 500_000)]);
    }

    // A model at work on a hard task thinks for minutes and says nothing meanwhile: at the SDK's hundred seconds
    // its turn was hung up on, and failed however often it was retried.
    [Fact]
    public void AHostedModel_IsWaitedOnForAQuarterOfAnHour()
    {
        BoundConfig().GetSection("openRouter")["answerTimeout"].ShouldBe("00:15:00");
        BindSettings(("openRouter:answerTimeout", "00:07:00")).OpenRouter.AnswerTimeout.ShouldBe(TimeSpan.FromMinutes(7));
        InjectorModule.ModelConfigOf(BindSettings(("openRouter:answerTimeout", "00:07:00"))).AnswerTimeout.ShouldBe(TimeSpan.FromMinutes(7));
    }

    // A model thinks a long conversation over before the first word of its summary: at a hundred seconds, every
    // summary of one was hung up on and none was ever written.
    [Fact]
    public void ASummary_IsWaitedOnForAQuarterOfAnHour()
    {
        BoundConfig().GetSection("openRouter")["summaryAnswerTimeout"].ShouldBe("00:15:00");
        InjectorModule.ModelConfigOf(BoundConfig().Get<AgentSettings>()!).SummaryAnswerTimeout.ShouldBe(TimeSpan.FromMinutes(15));
    }

    private static readonly string[] _sectionsReadElsewhere = ["Logging", "AllowedHosts", "Kestrel", "Memory"];

    private static SubAgentDefinition[] BoundSubAgents() =>
        BoundConfig().GetSection("subAgents").Get<SubAgentDefinition[]>()!;

    private static IConfigurationRoot BoundConfig() =>
        new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(RepoRoot(), "Agent", "appsettings.json"))
            .Build();

    // Every key each entry declares, paired with what the binder put on the matching definition.
    private static IEnumerable<(string Path, object? Bound)> Declared(
        string section, Func<string, object> definitionFor)
    {
        return Root()[section]!.AsArray()
            .Select(entry => entry!.AsObject())
            .SelectMany(entry =>
            {
                var definition = definitionFor(entry["id"]!.GetValue<string>());
                return entry.Select(key => ($"{entry["id"]}.{key.Key}", Bound(definition, key.Key)));
            });
    }

    private static object? Bound(object definition, string key) =>
        definition.GetType()
            .GetProperty(key, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)
            ?.GetValue(definition);

    // Every bar of the exec screen is in the shipped file, at the value measured with the shipped
    // wording (ExecScreenJevTests' cases), so production can be re-read against
    // the numbers that chose them rather than against a default nobody wrote down.
    [Fact]
    public void ExecScreen_ShipsEveryBarAtTheProbesValues()
    {
        var section = BoundConfig().GetSection("execScreen");
        var shipped = section.Get<ExecScreenSettings>()!;

        section.GetChildren().Select(c => c.Key).ShouldBe(
            ["enabled", "deadlineMs", "recentRequests", "requestChars", "servesBar", "destroysBar", "sendsOutBar", "runsDownloadedBar",
                "reachesLanBar"],
            ignoreOrder: true);
        shipped.Enabled.ShouldBeTrue();
        shipped.DeadlineMs.ShouldBe(1500);
        shipped.RecentRequests.ShouldBe(3);
        shipped.RequestChars.ShouldBe(1000);
        shipped.ServesBar.ShouldBe(0.6);
        shipped.DestroysBar.ShouldBe(0.4);
        shipped.SendsOutBar.ShouldBe(0.5);
        shipped.RunsDownloadedBar.ShouldBe(0.5);
        shipped.ReachesLanBar.ShouldBe(0.5);
        shipped.ShouldBe(new ExecScreenSettings());
    }

    // The local override is where a developer runs the agent against the compose stack, and a
    // channel server it does not list is one whose fires answer 503 there: every channel the
    // shipped file connects, the local one connects too, by the same id.
    [Fact]
    public void LocalOverride_ConnectsEveryChannelTheShippedFileDoes()
    {
        static IEnumerable<string> channelIds(JsonNode root) =>
            root["channelEndpoints"]!.AsArray().Select(e => e!["channelId"]!.GetValue<string>());

        var local = JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "Agent", "appsettings.Local.json")))!;

        channelIds(local).ShouldBe(channelIds(Root()), ignoreOrder: true);
    }

    private static JsonNode Root()
    {
        // Read the working tree, never AppContext.BaseDirectory: many referenced projects copy
        // their own appsettings.json to the test output, so Tests/bin/.../appsettings.json is
        // whichever one won the copy race -- not the Agent's. File.ReadAllText also strips the
        // UTF-8 BOM this file carries, which would otherwise fail JSON parsing.
        var json = File.ReadAllText(Path.Combine(RepoRoot(), "Agent", "appsettings.json"));
        return JsonNode.Parse(json)!;
    }

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Ziggurat.sln")))
        {
            dir = Path.GetDirectoryName(dir);
        }
        return dir ?? throw new InvalidOperationException("Ziggurat.sln not found above test directory");
    }
}