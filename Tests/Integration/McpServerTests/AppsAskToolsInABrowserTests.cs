using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Tools;
using Infrastructure.Clients.Channels;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// An ask's own tools as a page in a browser has them: the library's loop, from the model's call to the page's function
// and back, whatever that function does, and what ends it early. The wire under it is AppsAsksTests.Tools'.
public class AppsAskToolsInABrowserTests
{
    [Fact]
    public async Task AnAsksTools_AreCarriedOutByThePagesFunctions_UntilTheReply()
    {
        await using var app = await OpenAsync();
        var agent = await app.Server.AgentAsync();
        var asking = SaidAsync(app,
            """
            await apps.ask('What can I cook?', {
              schema: { name: 'dish', schema: { type: 'object' } },
              tools: {
                find: {
                  description: 'Finds my recipes.',
                  parameters: { type: 'object', properties: { with: { type: 'string' } } },
                  run: async ({ with: food }, { signal }) => { await new Promise(done => setTimeout(done)); return [`${food} pie 🍲`, signal === undefined]; }
                },
                say: { description: 'Says it.', run: () => 'As it is, 🍲'.slice(0, -1) },
                clear: { description: 'Clears.', run() { this.cleared = true; } }
              }
            })
            """);
        var turn = await NextAsync(agent);

        turn.AppTurn!.Tools.Select(tool => (tool.Name, tool.Description)).ShouldBe(
            [("find", "Finds my recipes."), ("say", "Says it."), ("clear", "Clears.")]);
        turn.AppTurn.Tools[0].Parameters.GetProperty("properties").GetRawText().ShouldBe("""{"with":{"type":"string"}}""");
        JsonNode.DeepEquals(
            JsonNode.Parse(await CallAsync(agent, turn, "find", """{"with":"Leek"}""")),
            JsonNode.Parse("""["Leek pie 🍲",true]""")).ShouldBeTrue();
        // Words are what the model reads as they are, half a character made whole; nothing returned is told as done.
        (await CallAsync(agent, turn, "say")).ShouldBe("As it is, �");
        (await CallAsync(agent, turn, "clear")).ShouldBe("Done.");
        await ReplyAsync(agent, turn, """{"dish":"Leek pie"}""");

        var answer = JsonNode.Parse(await asking)!;
        answer["value"]!.ToJsonString().ShouldBe("""{"dish":"Leek pie"}""");
        answer["conversation"]!.GetValue<string>().ShouldBe(turn.ConversationId);
        (await app.ErrorsAsync()).ShouldBeEmpty();
        app.Violations.ShouldBeEmpty();
    }

    // The model reads why and goes on to its reply. The app's author is told of each, a refused read as the read it was.
    [Fact]
    public async Task AToolThatFails_IsTheModelsToRead_AndTheAuthorsToFix_AndEndsNoAsk()
    {
        await using var app = await OpenAsync();
        var agent = await app.Server.AgentAsync();
        var asking = SaidAsync(app,
            $$"""
            (await apps.ask('Try them', { tools: {
              throws: { description: 'Throws.', run: () => { throw new RangeError('The fridge is shut.'); } },
              rejects: { description: 'Rejects.', run: () => Promise.reject('no Error') },
              reads: { description: 'Reads.', run: () => apps.read('/vault/a.md') },
              large: { description: 'Says too much.', run: () => '🍲'.repeat({{AppAsks.MaxToolResultBytes / 4}}) },
              circles: { description: 'Has no JSON.', run: () => { const circle = {}; circle.self = circle; return circle; } }
            } })).text
            """);
        var turn = await NextAsync(agent);

        (await FailureAsync(agent, turn, "throws")).ShouldBe("The fridge is shut.");
        (await FailureAsync(agent, turn, "rejects")).ShouldBe("no Error");
        (await FailureAsync(agent, turn, "reads")).ShouldNotBeNullOrWhiteSpace();
        (await FailureAsync(agent, turn, "large")).ShouldContain("ask it for less");
        (await FailureAsync(agent, turn, "circles")).ShouldContain("circular");
        (await FailureAsync(agent, turn, "toString")).ShouldBe("The app has no tool 'toString'.");
        await ReplyAsync(agent, turn, "None works.");

        (await asking).ShouldBe("\"None works.\"");
        var reported = "";
        await Eventually.Until(
            async () => (reported = await app.ErrorsAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length >= 6,
            "each failure is reported");
        reported.ShouldContain("RangeError: The fridge is shut.");
        reported.ShouldContain("The tool 'rejects' threw string, not an Error");
        reported.Split('\n').Count(line => line.Contains("/vault/a.md")).ShouldBe(1);
        reported.ShouldContain("\"read\"");
        reported.ShouldNotContain("\"rejection\"");
    }

    // A tool may ask the person something and never settle: the ask ends as the page gives up all the same, as the
    // abort it is, and so does the assistant's turn.
    [Fact]
    public async Task AnAskGivenUpWhileAToolRuns_EndsAtOnce_AndStopsTheTurn()
    {
        await using var app = await OpenAsync();
        var agent = await app.Server.AgentAsync();
        var asking = SaidAsync(app,
            """
            await (() => {
              const stop = new AbortController();
              return apps.ask('Ask me', {
                signal: stop.signal,
                tools: { choose: { description: 'Asks me.', run: () => { setTimeout(() => stop.abort()); return new Promise(() => {}); } } }
              }).catch(error => error.name);
            })()
            """);
        var turn = await NextAsync(agent);

        (await CallAsync(agent, turn, "choose")).ShouldBe(AppAsks.PageGone);

        (await asking).ShouldBe("\"AbortError\"");
        var cancel = await NextAsync(agent);
        (cancel.Sender, cancel.ConversationId).ShouldBe((ChannelProtocol.SystemSender, turn.ConversationId));
        (await app.ErrorsAsync()).ShouldBeEmpty();
    }

    // What the page alone can tell is wrong is refused as the server refuses the rest, before anything is asked.
    [Theory]
    [InlineData("{ find: { description: 'Finds.' } }", "The tool 'find' has no run function.")]
    [InlineData("[{ name: 'find', description: 'Finds.', run: () => 1 }]", "The tools of an ask are an object, each under its name.")]
    [InlineData("{ find: { run: () => 1 } }", "The tool 'find' has no description: say what it does and when to call it.")]
    public async Task ToolsDeclaredWrong_AreAnAskError_SayingWhatIsWrong(string tools, string message)
    {
        await using var app = await OpenAsync();

        JsonNode.Parse(await SaidAsync(app,
                $"await apps.ask('Hi', {{ tools: {tools} }}).catch(error => [error instanceof apps.AskError, error.errorCode, error.message])"))!
            .AsArray().Select(said => said!.ToString()).ShouldBe(["true", ToolError.Codes.InvalidArgument, message]);
    }

    private static async Task<ChannelMessage> NextAsync(McpChannelConnection agent)
    {
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        return await agent.Messages.FirstAsync(wait.Token);
    }

    private static Task<string> CallAsync(McpChannelConnection agent, ChannelMessage turn, string tool, string arguments = "{}") =>
        agent.CallPageToolAsync(new CallPageToolParams
        {
            TurnKey = turn.TurnKey!, Tool = tool, Arguments = JsonDocument.Parse(arguments).RootElement
        }, CancellationToken.None);

    private static async Task<string> FailureAsync(McpChannelConnection agent, ChannelMessage turn, string tool) =>
        ToolErrorResult.FromEnvelope(JsonNode.Parse(await CallAsync(agent, turn, tool)))!.Message;

    private static async Task ReplyAsync(McpChannelConnection agent, ChannelMessage turn, string text)
    {
        var reply = new SendReplyParams
        {
            ConversationId = turn.ConversationId, Content = text, ContentType = ReplyContentType.Text, IsComplete = false,
            MessageId = "resp_1", TurnKey = turn.TurnKey, AgentInitiated = false
        };
        await agent.SendReplyAsync(reply, CancellationToken.None);
        await agent.SendReplyAsync(
            reply with { Content = "", ContentType = ReplyContentType.StreamComplete, IsComplete = true }, CancellationToken.None);
    }

    private static Task<string> SaidAsync(AppInABrowser app, string expression) =>
        app.Page.EvaluateAsync<string>($"async () => JSON.stringify({expression}) ?? 'undefined'");

    private static async Task<AppInABrowser> OpenAsync()
    {
        var server = await AppsServer.StartAsync(s => s with { AppsDomain = "apps.localhost" });
        var id = AppsServer.IdIn(await server.AppAsync(AppsServer.Her, "freezer", "Freezer"));
        await server.CreateAsync(AppsServer.Her, "/freezer/app.json",
            """{"name":"Freezer","accentColor":"#2f6fed","description":"My freezer.","instructions":"asks.md"}""", overwrite: true);
        await server.CreateAsync(AppsServer.Her, "/freezer/asks.md", "Answer in one word.");
        await server.CreateAsync(AppsServer.Her, "/freezer/index.html", "<!doctype html><html><body><p>Freezer</p></body></html>");
        await server.ExecAsync(AppsServer.Her, "/freezer", "./publish");
        return await AppInABrowser.AtAsync(server, server.Published("freezer", id));
    }
}