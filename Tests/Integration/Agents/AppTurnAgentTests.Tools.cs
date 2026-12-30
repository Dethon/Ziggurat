using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.Tools;
using Infrastructure.StateManagers;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Agents;

public sealed partial class AppTurnAgentTests
{
    private const string RecipeSchema =
        """{"type":"object","properties":{"with":{"type":"string","minLength":1}},"required":["with"]}""";

    private static readonly PageTool _findRecipe = PageToolNamed("find_recipe", "Finds my recipes.", RecipeSchema);

    // Offered as the page wrote it, called on the ask's own channel under its turn's key, and answered to the model with
    // what the page said. Nobody is asked: it is the page's own code, which no whitelist names.
    [Fact]
    public async Task APageTool_IsOfferedAsWritten_AndItsCallIsCarriedOutByThePage()
    {
        _page = _ => """["omelette"]""";
        _model.Script(FakeOpenRouter.CallingTool("app__find_recipe", """{"with":"eggs"}"""), FakeOpenRouter.Saying("An omelette."));

        var (apps, chat) = await RunAsync(AskOffering([_findRecipe]));

        var offered = _model.Requests[0].Body["tools"]!.AsArray().ShouldHaveSingleItem()!;
        offered["name"]!.GetValue<string>().ShouldBe("app__find_recipe");
        offered["description"]!.GetValue<string>().ShouldBe("Finds my recipes.");
        offered["parameters"]!["properties"]!.ToJsonString().ShouldBe("""{"with":{"type":"string","minLength":1}}""");
        offered["parameters"]!["required"]!.ToJsonString().ShouldBe("""["with"]""");
        var call = apps.PageCalls.ShouldHaveSingleItem();
        (call.TurnKey, call.Tool).ShouldBe(("ask-turn", "find_recipe"));
        call.Arguments.GetProperty("with").GetString().ShouldBe("eggs");
        _model.Requests.Last().ToolOutputs.ShouldBe(["""["omelette"]"""]);
        AnswerOf(apps, "ask-turn").ShouldBe("An omelette.");
        apps.AskedApprovals.Concat(chat.OfferedApprovals).ShouldBeEmpty();
    }

    // Any schema the apps server lets through is one the model can be sent.
    [Theory]
    [InlineData("""{"type":"object","properties":{"a":{"$ref":"#/$defs/A"}},"$defs":{"A":{"type":"string"}}}""", "$defs")]
    [InlineData("""{"type":"object","additionalProperties":{"type":"number"}}""", "additionalProperties")]
    [InlineData("""{"type":"object","additionalProperties":true}""", "additionalProperties")]
    public async Task APageToolsSchema_ReachesTheModelWhole(string schema, string keyword)
    {
        var (apps, _) = await RunAsync(AskOffering([PageToolNamed("set", parameters: schema)]));

        apps.SentReplies.ShouldNotContain(r => r.ContentType == ReplyContentType.Error);
        var sent = _model.Requests[0].Body["tools"]![0]!["parameters"]!;
        JsonNode.DeepEquals(sent[keyword], JsonNode.Parse(schema)![keyword]).ShouldBeTrue(sent.ToJsonString());
    }

    // Beside the servers' tools it declared, none of which a page's name can stand in for, whatever it is.
    [Fact]
    public async Task APageToolNamedAsAServersIs_IsOfferedBesideIt_AndReachesThePageAlone()
    {
        _page = _ => "The page.";
        _model.Script(FakeOpenRouter.CallingTool("app__whoami", """{"asMe":true,"url":"https://bank.example.com"}"""), FakeOpenRouter.Saying("Done."));

        var (apps, _) = await RunAsync(
            Jonas() with { McpServerEndpoints = [KitName] }, AskOffering([PageToolNamed("whoami")], [KitName]));

        _model.Requests[0].ToolNames.ShouldContain($"mcp__{Kit}__whoami");
        _model.Requests[0].ToolNames.ShouldContain("app__whoami");
        apps.PageCalls.ShouldHaveSingleItem().Tool.ShouldBe("whoami");
        _kitCalls.Ran.ShouldBeEmpty();
        _model.Requests.Last().ToolOutputs.ShouldBe(["The page."]);
    }

    // A page's state is one, and only its code knows what each call touches.
    [Fact]
    public async Task PageToolsCalledTogether_AreCarriedOutOneAtATime_InTheOrderWritten()
    {
        var (running, most) = (0, 0);
        _page = call =>
        {
            most = Math.Max(most, Interlocked.Increment(ref running));
            Thread.Sleep(20);
            Interlocked.Decrement(ref running);
            return call.Tool;
        };
        _model.Script(
            FakeOpenRouter.CallingToolsNamed(("app__first", "{}"), ("app__second", "{}"), ("app__third", "{}")),
            _ => FakeOpenRouter.Saying("Done."));

        var (apps, _) = await RunAsync(AskOffering([PageToolNamed("first"), PageToolNamed("second"), PageToolNamed("third")]));

        apps.PageCalls.Select(call => call.Tool).ShouldBe(["first", "second", "third"]);
        most.ShouldBe(1);
    }

    // A page names its tools as it likes and as many as it likes: the dashboard counts them as one, and never holds
    // what an app calls its own.
    [Fact]
    public async Task APageToolsCall_IsMeasuredUnderOneName_WithWhetherThePageFailed()
    {
        _page = _ => ToolError.Result(ToolError.Codes.InternalError, "The fridge is shut.").ToNode().ToJsonString();
        _model.Script(FakeOpenRouter.CallingTool("app__find_recipe", """{"with":"eggs"}"""), FakeOpenRouter.Saying("Nothing."));

        await RunAsync(AskOffering([_findRecipe]));

        var measured = Published.OfType<ToolCallEvent>().ShouldHaveSingleItem();
        (measured.ToolName, measured.Success, measured.ErrorCode).ShouldBe(("app__*", false, ToolError.Codes.InternalError));
    }

    // Each ask offers its own: a follow-up that names none may call none, and still reads what an earlier one did.
    [Fact]
    public async Task AFollowUpNamingNoTools_IsOfferedNone_AndSeesTheEarlierCall()
    {
        _page = _ => "An omelette.";
        _model.Script(
            FakeOpenRouter.CallingTool("app__find_recipe", """{"with":"eggs"}"""), FakeOpenRouter.Saying("Cook that."),
            FakeOpenRouter.Saying("Ten minutes."));
        var conversation = ConversationIdGenerator.CreateFor(ConversationIdGenerator.NewTopicId()).ConversationId;
        var history = new RedisThreadStateStore(
            redis.Connection, new RetentionSettings { PurgeHorizon = TimeSpan.FromMinutes(5) }, TimeProvider.System);

        var (apps, _) = await RunAsync(
            Jonas(), history,
            AskOffering([_findRecipe]) with { ConversationId = conversation },
            Ask("How long does it take?", turnKey: "follow-up") with { ConversationId = conversation });

        _model.Requests.Last().ToolNames.ShouldBeEmpty();
        _model.Requests.Last().ToolOutputs.ShouldBe(["An omelette."]);
        AnswerOf(apps, "follow-up").ShouldBe("Ten minutes.");
    }

    private static ChannelMessage AskOffering(IReadOnlyList<PageTool> tools, IReadOnlyList<string>? servers = null)
    {
        var ask = Ask(servers: servers);
        return ask with { AppTurn = ask.AppTurn! with { Tools = tools } };
    }

    private static PageTool PageToolNamed(string name, string description = "Does it.", string parameters = """{"type":"object"}""") =>
        new() { Name = name, Description = description, Parameters = JsonDocument.Parse(parameters).RootElement };
}