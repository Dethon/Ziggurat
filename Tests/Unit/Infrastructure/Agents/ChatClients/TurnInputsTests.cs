using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// What a turn may show its model: by who would answer it, by what the provider or the household's box says
// the model takes, and by the moment it is asked.
public sealed class TurnInputsTests
{
    private const string Luna = "openai/gpt-6-luna";
    private const string Astra = "openai/gpt-6.3-astra";
    private const string Glm = "z-ai/glm-5.3";
    private const string Connection = "connection-1";

    private static readonly ChatGptPlan _servesLuna = new(Connection, [new("gpt-6-luna")]);

    private readonly FakeTimeProvider _clock = new();
    private readonly ChatGptPlanSessions _sessions;

    public TurnInputsTests() => _sessions = Sessions(webSocket: true);

    // Only OpenRouter takes sound and video. What the plan would answer is shown neither, and nor is what
    // nobody but the plan may answer; a picture and a PDF go to whoever answers.
    [Theory]
    [InlineData(Glm, Pays.Key, Plan.None, true)]
    [InlineData(Luna, Pays.Key, Plan.None, true)]
    [InlineData(Luna, Pays.Key, Plan.Answers, false)]
    [InlineData(Astra, Pays.Key, Plan.Answers, true)]
    [InlineData(Glm, Pays.Key, Plan.Answers, true)]
    [InlineData(Luna, Pays.Key, Plan.LeftAlone, true)]
    [InlineData(Luna, Pays.Key, Plan.StoodAside, true)]
    [InlineData(Luna, Pays.PlanAlone, Plan.Answers, false)]
    [InlineData(Luna, Pays.PlanAlone, Plan.LeftAlone, false)]
    [InlineData(Astra, Pays.PlanAlone, Plan.Answers, false)]
    [InlineData(Glm, Pays.PlanAlone, Plan.Answers, false)]
    [InlineData(Luna, Pays.KeyNotForOpenAis, Plan.Answers, false)]
    [InlineData(Luna, Pays.KeyNotForOpenAis, Plan.LeftAlone, false)]
    [InlineData(Astra, Pays.KeyNotForOpenAis, Plan.Answers, false)]
    [InlineData(Glm, Pays.KeyNotForOpenAis, Plan.Answers, true)]
    public void SoundAndVideo_AreShownWhereOpenRouterAnswers(string model, Pays pays, Plan plan, bool played)
    {
        var payer = _servesLuna with { AllowsOpenRouter = pays != Pays.KeyNotForOpenAis };
        var openRouterPays = pays != Pays.PlanAlone;
        var inputs = new TurnInputs(new ModelAccess(openRouterPays, plan == Plan.None ? null : payer));
        if (plan == Plan.LeftAlone)
        {
            _sessions.Pause(Connection, "wait");
        }

        inputs.Of(model, plan is Plan.None or Plan.StoodAside ? null : Payment(payer, openRouterPays))
            .ShouldBe(new ModelInputs(model, Images: true, Video: played, Documents: true, Audio: played));
    }

    public enum Pays
    {
        Key,
        PlanAlone,

        // Its owner keeps OpenRouter from answering for OpenAI's models.
        KeyNotForOpenAis
    }

    public enum Plan
    {
        None,
        Answers,

        // At its limit, so it is asked nothing for a while.
        LeftAlone,

        // It did not take this very request, which is made again of OpenRouter.
        StoodAside
    }

    [Theory]
    [InlineData(new AttachmentKind[0], false)]
    [InlineData(new AttachmentKind[0], true)]
    [InlineData(new[] { AttachmentKind.Image }, false)]
    [InlineData(new[] { AttachmentKind.Video }, false)]
    [InlineData(new[] { AttachmentKind.Document }, false)]
    [InlineData(new[] { AttachmentKind.Image, AttachmentKind.Video, AttachmentKind.Document }, true)]
    public void AHostedModel_IsShownWhatItsProviderListsForIt(AttachmentKind[] kinds, bool hears)
    {
        var inputs = new TurnInputs(new ModelAccess(OpenRouter: true, _servesLuna), new Listed(kinds, hears));
        var (images, video, documents) =
            (kinds.Contains(AttachmentKind.Image), kinds.Contains(AttachmentKind.Video), kinds.Contains(AttachmentKind.Document));

        inputs.Of(Luna, plan: null).ShouldBe(new ModelInputs(Luna, images, video, documents, hears));
        inputs.Of(Luna, Payment(_servesLuna)).ShouldBe(new ModelInputs(Luna, images, Video: false, documents, Audio: false));
    }

    // A blip at the provider takes nothing from anybody, and nor does a host that knows of no provider.
    [Fact]
    public void AModelNothingIsKnownOf_IsShownEverything() =>
        TurnInputs.Permissive.Of(Glm, plan: null).ShouldBe(ModelInputs.Everything(Glm));

    // The provider's list knows nothing of a box, and a box takes no sound and hands none on to be heard elsewhere.
    [Theory]
    [InlineData("lemonade/sees", true, false, false)]
    [InlineData("Lemonade/SEES", true, false, false)]
    [InlineData("lemonade/watches", false, true, true)]
    [InlineData("lemonade/just-loaded", true, true, true)]
    public void ALemonadeModel_IsShownWhatItsBoxSaysItTakes(string model, bool images, bool video, bool documents)
    {
        var box = new LemonadeHost(new LemonadeChatHostOptions { ApiUrl = "http://box.test:13305/api/v1" }, new FixedLemonadeModelSource(
        [
            new LemonadeModel("sees", [AttachmentKind.Image], null),
            new LemonadeModel("watches", [AttachmentKind.Video, AttachmentKind.Document], null)
        ]));
        var inputs = new TurnInputs(new ModelAccess(OpenRouter: false, _servesLuna), new Listed([], hears: true), box, writesSoundDown: true);

        inputs.Of(model, Payment(_servesLuna), hasLine: true)
            .ShouldBe(new ModelInputs(model, images, video, documents, Audio: false, OnChatGptPlan: false, SoundWrittenDown: false));
    }

    // Who writes a sound down is a model of OpenRouter's, asked beside the turn: the turn's own model, and who
    // pays for it, say nothing of that.
    [Theory]
    [InlineData(Luna)]
    [InlineData(Glm)]
    public void ASound_IsWrittenDownForAnyHostedModel_WhereOneIsThereToHearIt(string model)
    {
        TurnInputs inputs(bool writes) => new(new ModelAccess(OpenRouter: false, _servesLuna), writesSoundDown: writes);

        inputs(writes: true).Of(model, Payment(_servesLuna)).SoundWrittenDown.ShouldBeTrue();
        inputs(writes: true).Of(model, plan: null).SoundWrittenDown.ShouldBeTrue();
        inputs(writes: false).Of(model, plan: null).SoundWrittenDown.ShouldBeFalse();
    }

    // The room of the plan's line is for a request that goes over it, and for no other.
    [Theory]
    [InlineData(Luna, true, true, false, true)]
    [InlineData(Luna, false, true, false, false)]
    [InlineData(Luna, true, false, false, false)]
    [InlineData(Luna, true, true, true, false)]
    [InlineData(Astra, true, true, false, false)]
    public void ARequestIsOnThePlansLine_WhereTheConversationHasOneAndThePlanAnswers(
        string model, bool hasLine, bool takesSockets, bool leftAlone, bool onThePlan)
    {
        var sessions = Sessions(takesSockets);
        if (leftAlone)
        {
            sessions.Pause(Connection, "wait");
        }

        TurnInputs.Permissive.Of(model, Payment(_servesLuna, sessions: sessions), hasLine).OnChatGptPlan.ShouldBe(onThePlan);
    }

    [Fact]
    public void ARequestThePlanStoodAsideFrom_IsNotOnItsLine() =>
        TurnInputs.Permissive.Of(Luna, plan: null, hasLine: true).OnChatGptPlan.ShouldBeFalse();

    // A read and the send that shows it are minutes and a model apart, and each is answered for its own moment.
    [Fact]
    public void WhatATurnMayBeShown_IsAnsweredForTheMomentAndTheModelItIsAskedOf()
    {
        var inputs = new TurnInputs(new ModelAccess(OpenRouter: true, _servesLuna));
        var plan = Payment(_servesLuna);

        inputs.Of(Luna, plan).Audio.ShouldBeFalse();
        inputs.Of(Astra, plan).Audio.ShouldBeTrue();

        _sessions.Pause(Connection, "wait");
        inputs.Of(Luna, plan).Audio.ShouldBeTrue();

        _clock.Advance(new ChatGptPlanOptions().LimitPause);
        inputs.Of(Luna, plan).Audio.ShouldBeFalse();
    }

    private ChatGptPlanPayment Payment(ChatGptPlan plan, bool openRouterPays = true, ChatGptPlanSessions? sessions = null) =>
        new("0123456789abcdef0123456789abcdef", plan, sessions ?? _sessions, openRouterPays);

    private ChatGptPlanSessions Sessions(bool webSocket) => new(
        Mock.Of<IChatGptPlanTokens>(), new ChatGptPlanOptions { ApiUrl = "https://openai.test/v1/", WebSocket = webSocket }, _clock);

    private sealed class Listed(IReadOnlyList<AttachmentKind> kinds, bool hears) : IModelCapabilityCatalog
    {
        public IReadOnlyList<AttachmentKind> GetAcceptedAttachmentKinds(string modelId) => kinds;

        public bool AcceptsAudio(string modelId) => hears;
    }
}