using System.Text.Json.Nodes;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// The model a manifest names is the one its asks are answered on only where the agent may switch to it:
// the agent answers a turn patched to any other on its own model and says so nowhere a builder reads
// (a published app named a model the deployment did not offer, and every ask ran on another). So a
// publish is held to what the agent registered, the same set its turns are: the deployment's models,
// the household's own box's, and the building agent's own.
public class AppsPublishingModelTests
{
    private const string Offered = "z-ai/glm-5.3-flash";
    private const string HerBox = "lemonade/Qwen3.8-27B-GGUF";
    private const string TheirBox = "lemonade/Gemma-4-12B-it-GGUF";

    [Fact]
    public async Task Publish_RefusesAModelTheAgentMayNotSwitchTo_NamingThoseItMay()
    {
        await using var server = await ServerWithModelsAsync();
        await WriteAsync(server, "x-ai/grok-4.7");

        var refused = await server.ExecAsync(AppsServer.Her, "/casa", "./publish");

        refused["exitCode"]!.GetValue<int>().ShouldBe(1, refused.ToJsonString());
        var said = refused["stderr"]!.GetValue<string>();
        said.ShouldStartWith("nothing published: the model 'x-ai/grok-4.7' is not one");
        said.ShouldContain(Offered);
        said.ShouldContain(HerBox);
        said.ShouldNotContain(TheirBox);
        Stdout(await server.ExecAsync(AppsServer.Her, "/casa", "./history")).ShouldStartWith("no commits yet");
    }

    // As the agent reads a patch: an id in any case, the household's own box's model, and its own model,
    // which it runs whatever the deployment offers.
    [Theory]
    [InlineData(Offered)]
    [InlineData("Z-AI/GLM-5.3-Flash")]
    [InlineData(HerBox)]
    [InlineData(AppsServer.JonasModel)]
    public async Task Publish_TakesAModelTheAgentMaySwitchTo(string model)
    {
        await using var server = await ServerWithModelsAsync();
        await WriteAsync(server, model);

        var published = await server.ExecAsync(AppsServer.Her, "/casa", "./publish");

        published["exitCode"]!.GetValue<int>().ShouldBe(0, published.ToJsonString());
    }

    // A box is its household's: another's model is one this household's agent refuses.
    [Fact]
    public async Task Publish_RefusesAnotherHouseholdsBoxsModel()
    {
        await using var server = await ServerWithModelsAsync();
        await WriteAsync(server, TheirBox);

        var refused = await server.ExecAsync(AppsServer.Her, "/casa", "./publish");

        refused["exitCode"]!.GetValue<int>().ShouldBe(1, refused.ToJsonString());
        refused["stderr"]!.GetValue<string>().ShouldContain($"the model '{TheirBox}' is not one");
    }

    // Before the agent has registered, nothing says which models it offers: a model is neither taken
    // unjudged nor called one the agent refuses, and an app naming none publishes as ever.
    [Fact]
    public async Task Publish_BeforeTheAgentRegistered_RefusesAModelAsUnchecked_AndTakesAnAppNamingNone()
    {
        await using var server = await AppsServer.StartAsync();
        await WriteAsync(server, Offered);
        await server.AppAsync(AppsServer.Her, "plain");
        await server.CreateAsync(AppsServer.Her, "/plain/index.html", "<h1>Plain</h1>");

        var refused = await server.ExecAsync(AppsServer.Her, "/casa", "./publish");
        var published = await server.ExecAsync(AppsServer.Her, "/plain", "./publish");

        refused["exitCode"]!.GetValue<int>().ShouldBe(1, refused.ToJsonString());
        refused["stderr"]!.GetValue<string>().ShouldStartWith($"nothing published: the model '{Offered}' could not be checked just now");
        refused["stderr"]!.GetValue<string>().ShouldNotContain("is not one");
        published["exitCode"]!.GetValue<int>().ShouldBe(0, published.ToJsonString());
    }

    // Who the household's agents are is asked only of a model the agent did not register, which may yet be
    // the building agent's own: an accounts service that does not answer stops no other publish, and of
    // that one says it could not be checked.
    [Theory]
    [InlineData(Offered)]
    [InlineData(null)]
    public async Task Publish_WithTheHouseholdsAgentsUnreadable_TakesAnOfferedModelAndAnAppNamingNone(string? model)
    {
        await using var server = await ServerWithModelsAsync();
        await WriteAsync(server, model);
        server.AgentNames.Down = true;

        var published = await server.ExecAsync(AppsServer.Her, "/casa", "./publish");

        published["exitCode"]!.GetValue<int>().ShouldBe(0, published.ToJsonString());
    }

    [Fact]
    public async Task Publish_WithTheHouseholdsAgentsUnreadable_RefusesAModelNotRegisteredAsUnchecked()
    {
        await using var server = await ServerWithModelsAsync();
        await WriteAsync(server, AppsServer.JonasModel);
        server.AgentNames.Down = true;

        var refused = await server.ExecAsync(AppsServer.Her, "/casa", "./publish");

        refused["exitCode"]!.GetValue<int>().ShouldBe(1, refused.ToJsonString());
        refused["stderr"]!.GetValue<string>()
            .ShouldStartWith($"nothing published: the model '{AppsServer.JonasModel}' could not be checked just now");
    }

    [Fact]
    public async Task Rollback_WithTheHouseholdsAgentsUnreadable_ServesTheCommit()
    {
        await using var server = await ServerWithModelsAsync();
        await WriteAsync(server, Offered);
        await server.ExecAsync(AppsServer.Her, "/casa", "./publish");
        await server.RegisterAgentsAsync(["openai/gpt-6-luna"]);
        server.AgentNames.Down = true;

        var rolled = await server.ExecAsync(AppsServer.Her, "/casa", "./rollback HEAD");

        rolled["exitCode"]!.GetValue<int>().ShouldBe(0, rolled.ToJsonString());
        Stdout(rolled).ShouldStartWith("already serving ");
    }

    // A rollback is the way back to a version that worked, so it serves whatever was published; where
    // that commit names a model the agent no longer offers, it says what its asks will run on instead.
    [Fact]
    public async Task Rollback_ToACommitNamingAModelNoLongerOffered_ServesIt_AndSaysSo()
    {
        await using var server = await ServerWithModelsAsync();
        await WriteAsync(server, Offered);
        await server.ExecAsync(AppsServer.Her, "/casa", "./publish");
        await server.RegisterAgentsAsync(["openai/gpt-6-luna"]);

        var rolled = await server.ExecAsync(AppsServer.Her, "/casa", "./rollback HEAD");

        rolled["exitCode"]!.GetValue<int>().ShouldBe(0, rolled.ToJsonString());
        Stdout(rolled).ShouldStartWith("already serving ");
        Stdout(rolled).ShouldContain($"the model '{Offered}' is not one");
    }

    [Fact]
    public async Task Rollback_ToACommitNamingAnOfferedModel_SaysNothingOfIt()
    {
        await using var server = await ServerWithModelsAsync();
        await WriteAsync(server, Offered);
        await server.ExecAsync(AppsServer.Her, "/casa", "./publish");

        var rolled = await server.ExecAsync(AppsServer.Her, "/casa", "./rollback HEAD");

        Stdout(rolled).ShouldNotContain("model");
    }

    // A model the household cannot pay for is one its turns are never switched to, whatever the agent
    // registered: on a ChatGPT plan alone, OpenAI's that the plan serves are all there is.
    [Fact]
    public async Task Publish_NamingAModelTheHouseholdCannotPayFor_IsRefused_NamingThoseItCan()
    {
        await using var server = await ServerWithModelsAsync();
        server.AgentNames.Paying = new HouseholdPaying(OwnKey: false, IsHome: false, new ChatGptPlan("a", [new("gpt-6-luna")]));
        await WriteAsync(server, Offered);

        var refused = await server.ExecAsync(AppsServer.Her, "/casa", "./publish");

        refused["exitCode"]!.GetValue<int>().ShouldBe(1, refused.ToJsonString());
        refused["stderr"]!.GetValue<string>().ShouldContain($"the model '{Offered}' is not one");
        refused["stderr"]!.GetValue<string>().ShouldContain("openai/gpt-6-luna");
    }

    private static async Task<AppsServer> ServerWithModelsAsync()
    {
        var server = await AppsServer.StartAsync();
        await server.RegisterAgentsAsync([Offered, "openai/gpt-6-luna"], new Dictionary<string, IReadOnlyList<PatchableModel>>
        {
            [AppsServer.Her.TenantId] = [new PatchableModel(HerBox, "Qwen3.8 27B")],
            [AppsServer.Neighbour.TenantId] = [new PatchableModel(TheirBox, "Gemma 4 12B")]
        });
        return server;
    }

    private static async Task WriteAsync(AppsServer server, string? model)
    {
        await server.CreateAsync(AppsServer.Her, "/casa/app.json",
            $$"""{"name":"Casa","accentColor":"#c2410c","description":"Mine."{{(model is null ? "" : $",\"model\":\"{model}\"")}}}""");
        await server.CreateAsync(AppsServer.Her, "/casa/index.html", "<h1>Casa</h1>");
    }

    private static string Stdout(JsonNode exec) => exec["stdout"]!.GetValue<string>();
}