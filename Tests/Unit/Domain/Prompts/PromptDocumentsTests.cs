using Domain.DTOs.Tunnel;
using Domain.Outposts;
using Domain.Prompts;
using Shouldly;
using Tests.Integration.McpServers;
using Tests.Unit.Deployment;

namespace Tests.Unit.Domain.Prompts;

// The shipped documents, read the way the deployment reads them: out of Domain's own assembly. The
// manifest is what they say, so a section with no document, or a document nobody embedded, is a
// prompt the deployment does not have.
public class PromptDocumentsTests
{
    private static readonly string _sourceDirectory =
        Path.Combine(McpServerRegistrations.RepoRoot, "Domain", "Prompts", "Sections");

    private static readonly string _skillDirectory =
        Path.Combine(McpServerRegistrations.RepoRoot, "Domain", "Prompts", "Skills");

    [Fact]
    public void Sections_AreWhatTheManifestDeclares()
    {
        PromptManifest.Declarations.Select(d => d.Name)
            .ShouldBe(PromptDocuments.Sections.Select(d => d.Name), ignoreOrder: true);

        foreach (var document in PromptDocuments.Sections)
        {
            var declared = PromptManifest.Find(document.Name).ShouldNotBeNull();
            declared.TokenBudget.ShouldBe(document.AsSection().TokenBudget, document.Name);
            declared.Claims.ShouldBe(document.Claims, document.Name);
        }
    }

    // Embedded by a wildcard, so a document the wildcard missed would simply not ship.
    [Fact]
    public void Sections_EveryDocumentInTheSourceTree_IsShipped_UnderItsOwnName()
    {
        var files = Directory.EnumerateFiles(_sourceDirectory, "*.md")
            .Select(Path.GetFileNameWithoutExtension)
            .ToList();

        files.ShouldNotBeEmpty();
        PromptDocuments.Sections.Select(d => d.Name).ShouldBe(files, ignoreOrder: true);
    }

    [Fact]
    public void Skills_AreWhatTheManifestDeclares()
    {
        PromptManifest.Skills.Select(s => s.Name)
            .ShouldBe(PromptDocuments.Skills.Select(d => d.Name), ignoreOrder: true);

        foreach (var document in PromptDocuments.Skills)
        {
            var declared = PromptManifest.FindSkill(document.Name).ShouldNotBeNull();
            declared.ShouldBeEquivalentTo(document.AsSkill());
        }
    }

    [Fact]
    public void Skills_EveryDocumentInTheSourceTree_IsShipped_UnderItsOwnName()
    {
        var files = Directory.EnumerateFiles(_skillDirectory, "*.md")
            .Select(Path.GetFileNameWithoutExtension)
            .ToList();

        files.ShouldNotBeEmpty();
        PromptDocuments.Skills.Select(d => d.Name).ShouldBe(files, ignoreOrder: true);
    }

    // What a household's agents start from: a barebones Jonas its owner names, Sugary, and a Nabu that
    // answers aloud.
    [Fact]
    public void AgentTemplates_AreABarebonesJonasSugaryAndNabu_EachADefinition()
    {
        PromptDocuments.AgentTemplates.Select(d => d.Name).ShouldBe(["jonas", "sugary", "nabu"], ignoreOrder: true);

        var jonas = AgentTemplates.Named("jonas").ShouldNotBeNull();
        jonas.Id.ShouldBe("jonas");
        jonas.Name.ShouldBe("Jonas");
        jonas.Description.ShouldNotBeNullOrWhiteSpace();
        jonas.EnabledFeatures.ShouldBe(["filesystem", "subagents", "memory"]);
        jonas.ProviderRouting.ShouldNotBeNull().Ignore.ShouldBe(["relace", "morph", "open-inference", "tenstorrent"]);
        jonas.UsesOutposts.ShouldBeTrue();

        var sugary = AgentTemplates.Named("sugary").ShouldNotBeNull();
        sugary.NoTools.ShouldBeTrue();
        sugary.McpServerEndpoints.ShouldBe(["http://mcp-sugary:8080/mcp"]);
        AgentTemplates.Named("jack").ShouldBeNull();
    }

    // The jonas template answers on the home's Jonas's model, at its effort and under its routing: the
    // home's is the one measured and tuned, and a new household's first agent is to answer as it does.
    [Fact]
    public void TheJonasTemplate_RunsTheHomesJonasModel_AtItsEffortAndUnderItsRouting()
    {
        var home = HomeAgents.Definition("jonas");
        var jonas = AgentTemplates.Named(AgentTemplates.Jonas).ShouldNotBeNull();

        jonas.Model.ShouldBe(home.Model);
        jonas.ReasoningEffort.ShouldBe(home.ReasoningEffort);
        jonas.ProviderRouting.ShouldBeEquivalentTo(home.ProviderRouting);
    }

    // The voice template is the home's Nabu without the home's tuning: its spoken rules and its routing
    // for a fast first word, every server the home's Nabu dials — Home Assistant included, a kit's own —
    // and the library beside them, since voice is one more channel and a command spoken to it reaches
    // everything the agent can do. The language is the household's, as every template's is.
    [Fact]
    public void TheNabuTemplate_SpeaksAsTheHomesNabuDoes_AndReachesEverythingTheAgentCanDo()
    {
        var home = HomeAgents.Definition("nabu");
        var nabu = AgentTemplates.Named(AgentTemplates.Nabu).ShouldNotBeNull();

        nabu.Name.ShouldBe("Nabu");
        nabu.PromptSections.ShouldBe([VoicePrompt.Name]);
        nabu.Model.ShouldBe(home.Model);
        nabu.ReasoningEffort.ShouldBe(home.ReasoningEffort);
        nabu.ProviderRouting.ShouldBeEquivalentTo(home.ProviderRouting);
        nabu.SharedRoutingSessionMinutes.ShouldNotBeNull();
        nabu.SharedRoutingSessionMinutes.ShouldBe(home.SharedRoutingSessionMinutes);
        nabu.UsesOutposts.ShouldBe(home.UsesOutposts);
        nabu.EnabledFeatures.ShouldBe(home.EnabledFeatures);
        nabu.WhitelistPatterns.ShouldBe(home.WhitelistPatterns);
        nabu.Language.ShouldBeNull();
        nabu.McpServerEndpoints.ShouldBe([.. home.McpServerEndpoints, "library"], ignoreOrder: true);
    }

    // Barebones: a template dials the deployment's shared servers at their compose addresses, and a
    // household's own servers by their server name — the tenant kit's, which each turn reaches only
    // where the household set it up. Never anything else, and never a machine: outposts are the
    // agent's by uses-outposts, not by name.
    [Fact]
    public void AgentTemplates_DialTheSharedServers_AndTheKitsOwnServersByName()
    {
        AgentTemplates.All.SelectMany(t => t.McpServerEndpoints)
            .ShouldAllBe(endpoint => endpoint.StartsWith("http://", StringComparison.Ordinal)
                                     || (TunnelCredentialProtocol.IsServerName(endpoint)
                                         && OutpostServerName.NameOf(endpoint) == null));
        AgentTemplates.Named("jonas")!.McpServerEndpoints.ShouldContain("vault");
    }

    // A household's chat agent reaches every kit server its household set up, Home Assistant and the
    // library among them: Casa Vidal's Jonas, asked for a download with its library connected, tried
    // fetching the torrent by hand on the person's laptop, and only its voice agent could set a watch.
    // What a household never set up is withheld per turn, so naming them costs it nothing.
    [Fact]
    public void JonasTemplate_NamesEveryKitServerAChatAgentUses()
    {
        AgentTemplates.Named("jonas")!.McpServerEndpoints
            .Where(TunnelCredentialProtocol.IsServerName)
            .ShouldBe(["vault", "sandbox", "websearch", "homeassistant", "library", "printer"], ignoreOrder: true);
    }

    // A template's description is its agents' identity line in every turn, and what a household's agent
    // reaches is its household's: its keys, features and own servers. Casa Rivas, with no Idealista key
    // and no web search, had its Jonas offer "búsqueda de vivienda" 6 times in 6 and reading web pages
    // 4 in 6 when asked what it could do, because the line listed real-estate searches.
    [Theory]
    [InlineData("jonas")]
    [InlineData("nabu")]
    public void AgentTemplates_DescriptionsNameNoCapabilityAHouseholdMayLack(string template)
    {
        var description = AgentTemplates.Named(template)!.Description!;

        description.ShouldNotMatch(@"(?i)real-estate|idealista|web search|download|printing|timers|sugary|notes|home automation|the home");
    }

    [Fact]
    public void AgentTemplates_EveryDocumentInTheSourceTree_IsShipped_UnderItsOwnName()
    {
        var files = Directory.EnumerateFiles(
                Path.Combine(McpServerRegistrations.RepoRoot, "Domain", "Prompts", "Agents"), "*.md")
            .Select(Path.GetFileNameWithoutExtension)
            .ToList();

        files.ShouldNotBeEmpty();
        PromptDocuments.AgentTemplates.Select(d => d.Name).ShouldBe(files, ignoreOrder: true);
    }

    // A template's header is what the definition carries; a key it does not know is a typo that would
    // otherwise be read as nothing.
    [Fact]
    public void AgentTemplate_AnUnknownKey_IsRefused()
    {
        var document = PromptDocument.Parse("x.md", "---\nname: x\nagent-name: X\nmodel: m\nmodle: m\n---\n\nWords.");

        Should.Throw<FormatException>(() => AgentTemplates.Read(document)).Message.ShouldContain("modle");
    }
}