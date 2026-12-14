using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Infrastructure.Agents;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents;

// The whitelist an agent checks a patch against: the configured ids, then whatever the Lemonade
// chat host has right now, under the host's namespace — read live, so a model that appeared after
// the agent was built is honoured and one that vanished is refused.
public sealed class PatchableModelWhitelistTests
{
    private sealed class LiveSource : ILemonadeModelSource
    {
        public IReadOnlyList<LemonadeModel> Current { get; set; } = [];
    }

    // A household with a ChatGPT plan and no key patches to the plan's models, and its box's.
    [Fact]
    public void Ids_LeaveOutWhatTheHouseholdCannotPayFor()
    {
        var source = new LiveSource { Current = [new LemonadeModel("local", [], null)] };
        var whitelist = new PatchableModelWhitelist(["z-ai/glm-5.2", "openai/gpt-6-luna"], source,
            new ModelAccess(OpenRouter: false, new ChatGptPlan("c", [new("gpt-6-luna")])));

        whitelist.Ids.ShouldBe(["openai/gpt-6-luna", "lemonade/local"]);
    }

    [Fact]
    public void Ids_AreTheConfiguredOnesThenTheHostsCurrentModelsNamespaced()
    {
        var source = new LiveSource { Current = [new LemonadeModel("Qwen3.8-27B-GGUF-UD-Q4_K_XL", [], null)] };
        var whitelist = new PatchableModelWhitelist(["z-ai/glm-5.2"], source, new ModelAccess(OpenRouter: true, Plan: null));

        whitelist.Ids.ShouldBe(["z-ai/glm-5.2", "lemonade/Qwen3.8-27B-GGUF-UD-Q4_K_XL"]);
    }

    [Fact]
    public void Ids_FollowTheSourceAsItChanges()
    {
        var source = new LiveSource();
        var whitelist = new PatchableModelWhitelist([], source, new ModelAccess(OpenRouter: true, Plan: null));
        whitelist.Ids.ShouldBeEmpty();

        source.Current = [new LemonadeModel("local", [], null)];
        whitelist.Ids.ShouldBe(["lemonade/local"]);

        source.Current = [];
        whitelist.Ids.ShouldBeEmpty();
    }
}