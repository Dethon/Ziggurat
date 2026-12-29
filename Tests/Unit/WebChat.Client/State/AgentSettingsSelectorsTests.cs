using Domain.DTOs.Channel;
using Shouldly;
using WebChat.Client.Models;
using WebChat.Client.State.AgentSettings;

namespace Tests.Unit.WebChat.Client.State;

public class AgentSettingsSelectorsTests
{
    private static readonly AgentCatalogEntry _jack = new(
        "jack", "Jack", null,
        "openai/gpt-5.6-luna", "low",
        [new PatchableModel("openai/gpt-5.6-luna", "GPT Luna"), new PatchableModel("z-ai/glm-5.2", "GLM 5.2")],
        AgentConfigPatch.SupportedEfforts);

    private const string Astra = "openai/gpt-6.3-astra";

    private static readonly AgentCatalogEntry _withAstra = _jack with
    {
        PatchableModels = [.. _jack.PatchableModels!, new PatchableModel(Astra, "GPT Astra", Efforts: [AgentConfigPatch.PersistentEffort])]
    };

    // An effort of a model's own is offered beside the common ones while that model is the one picked.
    [Fact]
    public void EffortsFor_AModelWithAnEffortOfItsOwn_OffersItLast_AndNoOtherModelDoes()
    {
        AgentSettingsSelectors.EffortsFor(_withAstra, Astra)
            .ShouldBe([.. AgentConfigPatch.SupportedEfforts, AgentConfigPatch.PersistentEffort]);
        AgentSettingsSelectors.EffortsFor(_withAstra, "z-ai/glm-5.2").ShouldBe(AgentConfigPatch.SupportedEfforts);
        AgentSettingsSelectors.EffortsFor(_withAstra, "unlisted/model").ShouldBe(AgentConfigPatch.SupportedEfforts);
    }

    // Picked on the model that takes it, the effort is sent; with another model picked it is the agent's
    // own again, since the server would run that turn on something the label did not say.
    [Theory]
    [InlineData(Astra, "persistent")]
    [InlineData("z-ai/glm-5.2", "low")]
    public void Sanitize_AnEffortOfOneModelsOwn_IsInEffectOnThatModelAlone(string model, string inEffect) =>
        AgentSettingsSelectors.Sanitize(new AgentModelSettings(model, AgentConfigPatch.PersistentEffort), _withAstra)
            .ShouldBe(new AgentModelSettings(model, inEffect));

    private static AgentSettingsState StateWith(AgentModelSettings settings) =>
        new() { ByAgent = new Dictionary<string, AgentModelSettings> { ["jack"] = settings } };

    [Fact]
    public void GetConfigPatch_AllValuesMatchDefaults_ReturnsNull()
    {
        var state = StateWith(new AgentModelSettings("openai/gpt-5.6-luna", "low"));

        AgentSettingsSelectors.GetConfigPatch(state, [_jack], "jack", null).ShouldBeNull();
    }

    [Fact]
    public void GetConfigPatch_ModelDiffers_ReturnsModelOnlyPatch()
    {
        var state = StateWith(new AgentModelSettings("z-ai/glm-5.2", "low"));

        AgentSettingsSelectors.GetConfigPatch(state, [_jack], "jack", null)
            .ShouldBe(new AgentConfigPatch { Model = "z-ai/glm-5.2" });
    }

    [Fact]
    public void GetConfigPatch_BothDiffer_ReturnsBothFields()
    {
        var state = StateWith(new AgentModelSettings("z-ai/glm-5.2", "max"));

        AgentSettingsSelectors.GetConfigPatch(state, [_jack], "jack", null)
            .ShouldBe(new AgentConfigPatch { Model = "z-ai/glm-5.2", ReasoningEffort = "max" });
    }

    // The label names what the next turn runs on, both halves of it: an override of one half once
    // showed that half alone, as though the other had been dropped.
    [Theory]
    [InlineData(null, null, "GPT Luna · low")]
    [InlineData("z-ai/glm-5.2", null, "GLM 5.2 · low")]
    [InlineData(null, "max", "GPT Luna · max")]
    [InlineData("z-ai/glm-5.2", "max", "GLM 5.2 · max")]
    public void Summary_NamesTheModelAndEffortInEffect_DefaultOrNot(string? model, string? effort, string expected)
    {
        var state = StateWith(new AgentModelSettings(model, effort));

        AgentSettingsSelectors.Summary(AgentSettingsSelectors.InEffect(state, null, _jack), _jack).ShouldBe(expected);
    }

    [Fact]
    public void Summary_NoSettingsStored_NamesTheAgentsOwn() =>
        AgentSettingsSelectors.Summary(AgentSettingsSelectors.InEffect(AgentSettingsState.Initial, null, _jack), _jack)
            .ShouldBe("GPT Luna · low");

    // An open conversation runs on its own pick, whatever was last picked elsewhere; a half it never
    // picked is the agent's own.
    [Fact]
    public void InEffect_AnOpenConversation_IsItsPickOverTheAgentsOwn()
    {
        var state = StateWith(new AgentModelSettings("z-ai/glm-5.2", "max"));
        var topic = new StoredTopic { AgentId = "jack", ConfigPatch = new AgentConfigPatch { ReasoningEffort = "high" } };

        AgentSettingsSelectors.InEffect(state, topic, _jack).ShouldBe(new AgentModelSettings("openai/gpt-5.6-luna", "high"));
    }

    // As the last pick is: a model the catalogue stopped listing is still the conversation's (ADR 0042),
    // an effort it no longer offers is the agent's.
    [Fact]
    public void InEffect_AConversationsStalePick_KeepsTheModelAndDropsTheEffort()
    {
        var topic = new StoredTopic
        {
            AgentId = "jack", ConfigPatch = new AgentConfigPatch { Model = "old/model", ReasoningEffort = "turbo" }
        };

        AgentSettingsSelectors.InEffect(AgentSettingsState.Initial, topic, _jack)
            .ShouldBe(new AgentModelSettings("old/model", "low"));
        AgentSettingsSelectors.GetConfigPatch(AgentSettingsState.Initial, [_jack], "jack", topic)
            .ShouldBe(new AgentConfigPatch { Model = "old/model" });
    }

    // An agent this page no longer lists still sends what the conversation holds.
    [Fact]
    public void GetConfigPatch_AConversationOfAnUnknownAgent_IsWhatItHolds()
    {
        var topic = new StoredTopic { AgentId = "ghost", ConfigPatch = new AgentConfigPatch { Model = "m" } };

        AgentSettingsSelectors.GetConfigPatch(AgentSettingsState.Initial, [_jack], "ghost", topic)
            .ShouldBe(new AgentConfigPatch { Model = "m" });
    }

    [Fact]
    public void GetConfigPatch_UnknownAgent_ReturnsNull()
    {
        var state = StateWith(new AgentModelSettings("z-ai/glm-5.2", "max"));

        AgentSettingsSelectors.GetConfigPatch(state, [_jack], "ghost", null).ShouldBeNull();
    }

    // A model the catalogue no longer lists is kept, not swapped for the default. Replacing it
    // silently changed which model answered without telling anyone, and the person's own pick is
    // the last thing that should be edited behind their back. The server decides what to do with
    // it: a Lemonade model it cannot serve fails the turn by name, a hosted one it does not offer
    // warns and answers on the agent's own. Either way the choice stays where the person left it.
    [Fact]
    public void Sanitize_ANonWhitelistedModel_IsKeptRatherThanSwappedForTheDefault()
    {
        var sanitized = AgentSettingsSelectors.Sanitize(new AgentModelSettings("old/model", "low"), _jack);

        sanitized.ShouldBe(new AgentModelSettings("old/model", "low"));
    }

    // Effort keeps its fallback while the model no longer has one. An effort is a small set of
    // fixed words the server warns and continues on, so a stale one costs nothing and showing it
    // as selected when it is not honoured would be the lie. A model names what answers.
    [Fact]
    public void Sanitize_UnknownEffort_FallsBackToDefault()
    {
        var sanitized = AgentSettingsSelectors.Sanitize(new AgentModelSettings("z-ai/glm-5.2", "turbo"), _jack);

        sanitized.ShouldBe(new AgentModelSettings("z-ai/glm-5.2", "low"));
    }

    // The lemon is a function of the id alone: the catalogue carries no provider field, and the
    // namespace a Lemonade model carries everywhere inside the system is what marks it here too.
    [Theory]
    [InlineData("lemonade/Qwen3.8-27B-GGUF-UD-Q4_K_XL", true)]
    [InlineData("Lemonade/gemma", true)]
    [InlineData("openai/gpt-5.6-luna", false)]
    [InlineData("lemonade", false)]
    [InlineData(null, false)]
    public void IsLemonadeModel_IsDecidedByThePrefixAlone(string? modelId, bool expected)
    {
        AgentSettingsSelectors.IsLemonadeModel(modelId).ShouldBe(expected);
    }

    // What the gear button and the listbox show for a model: its catalogue name when it has one,
    // the id itself when the catalogue no longer lists it, nothing for no override.
    [Fact]
    public void ModelNameFor_ReadsTheCatalogueNameAndFallsBackToTheId()
    {
        AgentSettingsSelectors.ModelNameFor(_jack, "z-ai/glm-5.2").ShouldBe("GLM 5.2");
        AgentSettingsSelectors.ModelNameFor(_jack, "lemonade/gone").ShouldBe("lemonade/gone");
        AgentSettingsSelectors.ModelNameFor(_jack, null).ShouldBeNull();
    }

    // The picker lists models under who made them, read off the id's first segment: creators in the
    // order the catalogue first names one, each one's models in the catalogue's order, and the
    // Lemonade host's last wherever discovery put them.
    [Fact]
    public void ModelGroups_GathersModelsUnderTheirCreatorInCatalogueOrder()
    {
        PatchableModel[] models =
        [
            new("lemonade/Qwen3", "Qwen3"),
            new("z-ai/glm-5.3", "GLM 5.3"),
            new("google/gemini-4-neon", "Gemini 4 Neon"),
            new("z-ai/glm-5.3-flash", "GLM 5.3 Flash"),
            new("meta/muse-ember-1.1", "Muse Ember 1.1")
        ];

        var groups = AgentSettingsSelectors.ModelGroups(models);

        groups.Select(g => g.Creator).ShouldBe(["Z.ai", "Google", "Meta", "Lemonade"]);
        groups[0].Models.Select(m => m.Name).ShouldBe(["GLM 5.3", "GLM 5.3 Flash"]);
        groups[3].Models.Select(m => m.Id).ShouldBe(["lemonade/Qwen3"]);
    }

    // A routing alias's tilde is not part of who made the model, a creator with no known spelling
    // is shown as its slug, and an id with no creator segment still has somewhere to be listed.
    [Theory]
    [InlineData("~deepseek/deepseek-v4-flash-latest:nitro", "DeepSeek")]
    [InlineData("OpenAI/gpt-6-luna", "OpenAI")]
    [InlineData("x-ai/grok-4.7", "xAI")]
    [InlineData("mistralai/mistral-large-4-0", "Mistral")]
    [InlineData("moonshotai/kimi-k3.2-flash", "Moonshot AI")]
    [InlineData("anthropic/claude-opus-5.5", "Anthropic")]
    [InlineData("newlab/first-model", "newlab")]
    [InlineData("bare-model", "Other")]
    public void ModelGroups_NamesTheCreatorFromTheIdsFirstSegment(string modelId, string expected)
    {
        AgentSettingsSelectors.ModelGroups([new PatchableModel(modelId, "A model")])
            .Single().Creator.ShouldBe(expected);
    }
}