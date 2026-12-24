using Domain.Agents;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Shouldly;

namespace Tests.Unit.Domain.Agents;

// Which models a household can pay for: everything with an OpenRouter key, OpenAI's that its ChatGPT
// plan serves with a plan, and its own box's either way. The picker and the agent both ask here, so
// what is offered is what a turn may be switched to.
public class ModelAccessTests
{
    private const string Luna = "openai/gpt-6-luna";
    private const string Astra = "openai/gpt-6.3-astra";
    private const string Glm = "z-ai/glm-5.3";

    private static readonly ChatGptPlan _plan = new("connection-1", [new("gpt-6-luna"), new("gpt-6-sol")]);
    private static readonly string[] _configured = [Glm, Astra, Luna];

    [Theory]
    [InlineData(true, false, Glm, true)]
    [InlineData(true, false, Luna, true)]
    [InlineData(false, true, Luna, true)]
    [InlineData(false, true, "OpenAI/GPT-6-Luna", true)]
    [InlineData(false, true, Astra, false)]
    [InlineData(false, true, Glm, false)]
    [InlineData(false, true, "z-ai/gpt-6-luna", false)]
    [InlineData(true, true, Glm, true)]
    [InlineData(false, false, Luna, false)]
    [InlineData(false, false, "lemonade/qwen3", true)]
    public void AModelIsServed_ByAKeyByThePlanOrByTheBox(bool key, bool plan, string model, bool served) =>
        new ModelAccess(key, plan ? _plan : null).Serves(model).ShouldBe(served);

    // An owner who keeps OpenRouter from answering for OpenAI's models while there is a plan: the plan's are the
    // plan's alone, one it does not have is nobody's, and every other maker's is OpenRouter's as ever.
    [Theory]
    [InlineData(Luna, true, false)]
    [InlineData(Astra, false, false)]
    [InlineData("OpenAI/gpt-6.3-astra", false, false)]
    [InlineData(Glm, true, true)]
    public void APlanAlone_LeavesOpenRouterNoneOfOpenAisModels(string model, bool served, bool byOpenRouter)
    {
        var access = new ModelAccess(OpenRouter: true, _plan with { AllowsOpenRouter = false });

        access.Serves(model).ShouldBe(served);
        access.OpenRouterServes(model).ShouldBe(byOpenRouter);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    public void OpenRouter_ServesOpenAisModels_WhereItIsPaidAndThePlanAllowsItOrThereIsNone(bool key, bool plan, bool served) =>
        new ModelAccess(key, plan ? _plan : null).OpenRouterServes(Luna).ShouldBe(served);

    [Fact]
    public void AModelNothingPaysFor_GivesWayToTheFirstConfiguredOneThePlanServes()
    {
        new ModelAccess(false, _plan).InPlaceOf(Glm, _configured).ShouldBe(Luna);
        new ModelAccess(false, _plan).InPlaceOf(Luna, _configured).ShouldBe(Luna);
        new ModelAccess(true, _plan).InPlaceOf(Glm, _configured).ShouldBe(Glm);
        new ModelAccess(false, null).InPlaceOf(Glm, _configured).ShouldBeNull();
        // A box's model is never put in place of a hosted one: the box is picked, never fallen back to.
        new ModelAccess(false, null).InPlaceOf(Glm, ["lemonade/qwen3"]).ShouldBeNull();
    }

    // With a key at hand and OpenRouter kept from OpenAI's models, the one that takes its place is the plan's
    // where it has any that is configured, not the first that would be billed for.
    [Fact]
    public void AModelThePlanAloneDoesNotHave_GivesWayToOneOfThePlans_AheadOfOneBilledFor()
    {
        var alone = new ModelAccess(OpenRouter: true, _plan with { AllowsOpenRouter = false });

        alone.InPlaceOf(Astra, _configured).ShouldBe(Luna);
        alone.InPlaceOf(Astra, [Glm, Astra]).ShouldBe(Glm);
        alone.InPlaceOf(Glm, _configured).ShouldBe(Glm);
    }

    // It is part of what an agent was built from and of which client a payer's calls share, so it is
    // compared by what it says; another sign-in is another plan, though it serves the same models.
    [Fact]
    public void APlan_IsComparedByItsConnectionAndModels()
    {
        _plan.ShouldBe(new ChatGptPlan("connection-1", [new("gpt-6-luna"), new("gpt-6-sol")]));
        _plan.GetHashCode().ShouldBe(new ChatGptPlan("connection-1", [new("gpt-6-luna"), new("gpt-6-sol")]).GetHashCode());
        _plan.ShouldNotBe(new ChatGptPlan("connection-2", [new("gpt-6-luna"), new("gpt-6-sol")]));
        _plan.ShouldNotBe(new ChatGptPlan("connection-1", [new("gpt-6-luna")]));
        // An open conversation is built again on an owner's change of it.
        _plan.ShouldNotBe(_plan with { AllowsOpenRouter = false });
    }

    [Theory]
    [InlineData(true, false, true, new[] { Glm, Astra, Luna, "lemonade/box" })]
    [InlineData(true, true, false, new[] { Luna, "lemonade/box" })]
    [InlineData(true, false, false, new[] { "lemonade/box" })]
    [InlineData(false, false, true, new[] { "lemonade/box" })]
    public void ThePicker_OffersOnlyWhatTheHouseholdCanPayFor(bool home, bool plan, bool deploymentPays, string[] offered)
    {
        var household = new HouseholdAgentNames("jonas", [new("jonas", "Jonas", null, Glm)])
        {
            Paying = new HouseholdPaying(OwnKey: false, home, plan ? _plan : null)
        };

        var entry = AgentCatalogBuilder.ForHousehold(
            household, Registered(), [new PatchableModel("lemonade/box", "box")], deploymentPays).ShouldHaveSingleItem();

        entry.PatchableModels!.Select(m => m.Id).ShouldBe(offered);
    }

    [Fact]
    public void AnAgentWhoseModelNothingPaysFor_IsShownOnTheOneItRunsOn()
    {
        var household = new HouseholdAgentNames("jonas", [new("jonas", "Jonas", null, Glm)])
        {
            Paying = new HouseholdPaying(OwnKey: false, IsHome: true, _plan)
        };

        var entry = AgentCatalogBuilder.ForHousehold(household, Registered(), [], deploymentPays: false).ShouldHaveSingleItem();

        entry.DefaultModel.ShouldBe(Luna);
        entry.DefaultModelAttachmentKinds.ShouldBe([AttachmentKind.Image]);
    }

    // An accounts service from before plans says nothing of who pays, and then nothing is left out.
    [Fact]
    public void AHouseholdWhosePayingIsUnsaid_IsOfferedEveryConfiguredModel()
    {
        var household = new HouseholdAgentNames("jonas", [new("jonas", "Jonas", null, Glm)]);

        AgentCatalogBuilder.ForHousehold(household, Registered()).Single().PatchableModels!.Select(m => m.Id).ShouldBe(_configured);
    }

    private static IReadOnlyList<AgentCatalogEntry> Registered() =>
    [
        new("jonas", "Jonas", null, Glm, PatchableModels:
        [
            new PatchableModel(Glm, "GLM", []),
            new PatchableModel(Astra, "Astra", [AttachmentKind.Image]),
            new PatchableModel(Luna, "Luna", [AttachmentKind.Image])
        ], DefaultModelAttachmentKinds: [])
    ];
}