using System.Net;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Security;
using Infrastructure.Clients.Channels;
using McpServerApps.Settings;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Fixtures.AskTurns;

namespace Tests.Integration.AppsRunner;

// A background script asks its building agent as its page would, and uses the answer. The agent is played
// over the wire by its own channel connection; what it may not do in such a turn is its own side's
// (AppTurnAgentTests, McpFileSystemBackendChangesNothingTests).
[Collection(AppsRunnerLanes.Scripts)]
public class AppsBackgroundAskTests(AppsRunnerContainer container) : AppsBackgroundDriver(container)
{
    private const string Instructions = "Say whether the freezer is worth telling.";

    // Asks, and tells the answer or how it was refused.
    private const string TellsTheAnswer =
        "await apps.notify({ title: 'Answer', body: await apps.ask('Hi').then((a) => a.text, (e) => `${e.name} ${e.errorCode}`) });";

    private static readonly byte[] _png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. Enumerable.Repeat((byte)7, 100_000)];

    // Everything a page's ask has, and the mark that nobody is there; for the run's person, on the assertion
    // its session was renewed for, with only the servers an owner approved.
    [Fact]
    public async Task AScriptsAsk_IsABackgroundTurnOfTheBuildingAgent_ForItsPerson_AndItsAnswerIsTheScripts()
    {
        var png = Convert.ToBase64String(_png);
        await using var server = await AskingAsync(
            $$"""
              const image = new File([Uint8Array.from(atob('{{png[..4000]}}'), (c) => c.charCodeAt(0))], 'shelf.png');
              const schema = { name: 'worth', schema: { type: 'object', properties: { why: { type: 'string' } }, required: ['why'], additionalProperties: false } };
              const { value, conversation } = await apps.ask('Worth telling?', { schema, files: [image, new Blob([image])] });
              if (value.why) await apps.notify({ title: 'Told', body: `${value.why} ${typeof conversation}` });
              """,
            manifest =>
            {
                manifest["asks"] = new JsonArray("sugary", "vault");
                manifest["model"] = "z-ai/glm-5.3-flash";
            });
        var host = Share(server, new AppReach { Reads = ["/sugary"], Asks = ["sugary"] });
        var app = (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single();
        var agent = await server.AgentAsync();
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Him, host, "his-session"), "his-phone");

        var passing = PassAsync(Interval);
        var turn = await NextTurnAsync(agent);

        turn.AgentId.ShouldBe("jonas");
        turn.Content.ShouldBe("Worth telling?");
        turn.AppTurn.ShouldNotBeNull();
        (turn.AppTurn.AppId, turn.AppTurn.Instructions, turn.AppTurn.Background).ShouldBe((app.Id, Instructions, true));
        turn.AppTurn.Servers.ShouldBe(["sugary"]);
        turn.Principal.ShouldBe(new Principal(AppChannels.Apps, AppsServer.Him.UserId, AppsServer.Him));
        ClaimOf(turn.Assertion, "sub").ShouldBe(AppsServer.Him.UserId);
        SignIns.Renewed.ShouldContain((AppsServer.Him.UserId, "his-session"));
        turn.CheckCallToken.ShouldBeNull();
        turn.ReviewCopy.ShouldBeNull();
        turn.ResponseFormat.ShouldNotBeNull().Name.ShouldBe("worth");
        turn.ConfigPatch.ShouldNotBeNull().Model.ShouldBe("z-ai/glm-5.3-flash");
        var images = turn.Attachments.ShouldNotBeNull();
        images.Select(image => (image.FileName, image.MediaType)).ShouldBe([("shelf.png", "image/png"), ("image", "image/png")]);
        (await FetchAsync(agent, images[0], turn, AppsServer.Him)).ShouldBe(Convert.FromBase64String(png[..4000]));
        await ReplyAsync(agent, turn, """{"why":"it is thawing"}""");
        await passing;

        Told().ShouldBe([("his-phone", "it is thawing string")]);
        // The assertion that proves him to the agent, and whose ask it is, stay on this side.
        string[] never = [turn.Assertion!, "eyJ", "his-session", AppsServer.Him.UserId, AppsServer.Him.TenantId, app.Id, host, "push.example.org"];
        never.Where(secret => Runner.SentToRunner.Any(message => message.Contains(secret, StringComparison.OrdinalIgnoreCase))).ShouldBeEmpty();
    }

    // One count for the app, whoever asks and from wherever: an owner's cap of two, one spent by the page and
    // one by a run, leaves the next run none, and it is told when that frees.
    [Fact]
    public async Task AScriptsAsk_CountsInTheAppsOneDailyCap_AndIsRefusedPastIt()
    {
        await using var server = await AskingAsync(
            "await apps.notify({ title: 'Answer', body: await apps.ask('Hi').then((a) => a.text, "
            + "(e) => `${e instanceof apps.AskError} ${e.errorCode} ${typeof e.envelope.freesAt}`) });");
        var host = Share(server);
        var app = (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single();
        server.AskCaps.Set(AppsServer.Her.TenantId, new() { Apps = new Dictionary<string, int> { [app.Id] = 2 } });
        var agent = await server.AgentAsync();
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-phone");
        var asked = server.AskAsync(host, """{"text":"From the page"}""", hers);
        await ReplyAsync(agent, await NextTurnAsync(agent), "Answered.");
        (await asked).StatusCode.ShouldBe(HttpStatusCode.OK);

        var passing = PassAsync(Interval);
        await ReplyAsync(agent, await NextTurnAsync(agent), "The second.");
        await passing;
        await PassAsync(Interval);

        Told().Select(told => told.Body).ShouldBe(["The second.", "true quota_exceeded string"]);
        await ShouldBeAsync(await server.AskAsync(host, """{"text":"Again"}""", hers), HttpStatusCode.TooManyRequests, "quota_exceeded");
    }

    // A run that ends, however it does, takes its ask with it: nobody is left to answer, so the turn is
    // cancelled, naming the agent its messages are grouped under.
    [Theory]
    [InlineData("done", "")]
    [InlineData("threw", "throw new Error('over');")]
    [InlineData("died", "Deno.exit(0);")]
    [InlineData("deadline", "await new Promise((done) => setTimeout(done, 1e6));")]
    [InlineData("cut off", "await call('cut', {});")]
    public async Task ARunThatEnds_CancelsItsAsk_NamingTheAgent(string how, string ending)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Runner.FromRunner = said => said.Contains("\"asked\"") ? asked.Task
            : said.Contains("\"cut\"") ? throw new IOException(how)
            : Task.CompletedTask;
        await using var server = await AskingAsync(
            $"apps.ask('Hi').catch(() => {{}});\nawait call('asked', {{}}).catch(() => {{}});\n{ending}",
            configure: s => s with { Background = s.Background with { Deadline = TimeSpan.FromSeconds(3) } });
        var host = Share(server);
        var agent = await server.AgentAsync();
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        var passing = PassAsync(Interval);
        var turn = await NextTurnAsync(agent);
        asked.SetResult();
        var cancel = await NextTurnAsync(agent);
        await passing;

        cancel.Sender.ShouldBe(ChannelProtocol.SystemSender);
        (cancel.ConversationId, cancel.AgentId).ShouldBe((turn.ConversationId, "jonas"));
    }

    // A script carries its own conversation on from run to run within the window. It is no page's, nor a
    // page's the script's: what a script asked about, a fetched page's words among it, would else be in the
    // history of a page's ask, which may write.
    [Fact]
    public async Task AConversation_IsContinuedByItsOwnScriptsAsksAlone()
    {
        await using var server = await AskingAsync(
            """
            const kept = await apps.state.get();
            const answer = await apps.ask('Go on', kept ? { conversation: kept } : {});
            await apps.state.set(answer.conversation);
            await apps.notify({ title: 'Answer', body: answer.text });
            """);
        var host = Share(server);
        var agent = await server.AgentAsync();
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-phone");
        var first = await AnsweredRunAsync(agent, "One.");
        var second = await AnsweredRunAsync(agent, "Two.");

        second.ConversationId.ShouldBe(first.ConversationId);
        second.TurnKey.ShouldNotBe(first.TurnKey);
        Told().Select(told => told.Body).ShouldBe(["One.", "Two."]);
        await ShouldBeAsync(
            await server.AskAsync(host, new JsonObject { ["text"] = "And?", ["conversation"] = first.ConversationId }.ToJsonString(), hers),
            HttpStatusCode.Gone, "conversation_expired");

        var asked = server.AskAsync(host, """{"text":"From the page"}""", hers);
        var pages = await NextTurnAsync(agent);
        pages.AppTurn!.Background.ShouldBeFalse();
        await ReplyAsync(agent, pages, "Answered.");
        await asked;
        await WriteAsync(server,
            $"await apps.notify({{ title: 'Answer', body: await apps.ask('Go on', {{ conversation: '{pages.ConversationId}' }}).then((a) => a.text, (e) => e.errorCode) }});");
        await ShouldRunAsync(server, "./publish");
        await PassAsync(Interval);

        Told()[^1].Body.ShouldBe("conversation_expired");
    }

    [Fact]
    public async Task AConversationPastItsWindow_IsExpired()
    {
        await using var server = await AskingAsync(
            """
            const kept = await apps.state.get();
            const answer = await apps.ask('Go on', kept ? { conversation: kept } : {}).catch((e) => ({ text: e.errorCode }));
            await apps.state.set(answer.conversation ?? null);
            await apps.notify({ title: 'Answer', body: answer.text });
            """, configure: s => s with { Asks = s.Asks with { FollowUpWindow = Interval / 2 } });
        var host = Share(server);
        var agent = await server.AgentAsync();
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        await AnsweredRunAsync(agent, "One.");
        await PassAsync(Interval);

        Told().Select(told => told.Body).ShouldBe(["One.", "conversation_expired"]);
    }

    // Each refusal is the page's own, thrown as it is there, and the run goes on. Nothing is sent.
    [Fact]
    public async Task WhatAPageIsRefused_AScriptIsToo()
    {
        await using var server = await AskingAsync(
            """
            const refused = [];
            const image = (bytes) => new Blob([new Uint8Array(bytes)]);
            for (const args of [
              [''], [5], ['Hi', { schema: 'not one' }], ['Hi', { person: 'user-him' }], ['Hi', { background: false }],
              ['Hi', { files: [image([1, 2, 3])] }], ['Hi', { files: [image([])] }],
              ['Hi', { files: Array(5).fill(image([0xff, 0xd8, 0xff, 1])) }], ['Hi', { conversation: 'never opened' }]
            ]) {
              await apps.ask(...args).then(() => refused.push('sent'), (e) => refused.push(`${e.name} ${e.errorCode}`));
            }
            for (const args of [null, 'Hi', { text: 'Hi', files: 'none' }, { text: 'Hi', files: [{ name: 5, base64: '' }] },
              { text: 'Hi', files: [{ name: 'a', base64: 'not base64!' }] }, { text: 'Hi', files: [{ name: 'a', base64: '', more: 1 }] }]) {
              await call('ask', args).then(() => refused.push('sent'), (e) => refused.push(`call ${e.errorCode}`));
            }
            for (const [i, line] of refused.entries()) await apps.notify({ title: `${i}`, body: line });
            """);
        var host = Share(server);
        var agent = await server.AgentAsync();
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        await PassAsync(Interval);

        Told().Select(told => told.Body).ShouldBe(
        [
            .. Enumerable.Repeat("AskError invalid_argument", 8), "AskError conversation_expired",
            .. Enumerable.Repeat("call invalid_argument", 6)
        ]);
        using var settled = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        await Should.ThrowAsync<OperationCanceledException>(async () => await agent.Messages.FirstAsync(settled.Token));
    }

    // A model may answer what can be read and not sent on: half of a character, or JSON nested too deep. It is
    // an invalid reply, as a page's is, and the script goes on.
    [Theory]
    [InlineData("""{"why":"cut \ud83d"}""", 0)]
    [InlineData("""{"why":DEEP}""", 62)]
    public async Task AReplyThatCannotBeSentOn_IsAnInvalidReply(string reply, int nested)
    {
        await using var server = await AskingAsync(
            """
            const schema = { name: 'worth', schema: { type: 'object', properties: { why: {} }, required: ['why'], additionalProperties: false } };
            const said = await apps.ask('Worth telling?', { schema }).then(() => 'answered', (error) => `${error.name} ${error.errorCode}`);
            await apps.notify({ title: 'Answer', body: said });
            """);
        var host = Share(server);
        var agent = await server.AgentAsync();
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        var passing = PassAsync(Interval);
        await ReplyAsync(agent, await NextTurnAsync(agent),
            reply.Replace("DEEP", new string('[', nested) + new string(']', nested)));
        await passing;

        Told().ShouldHaveSingleItem().Body.ShouldBe("AskError invalid_reply");
    }

    // What it set is not kept, so whatever the call was to do is tried again at the next run; and its author is
    // told which call it was.
    [Fact]
    public async Task AScriptThatEndsBeforeItsAskIsAnswered_Failed_AndKeepsNothing()
    {
        await using var server = await AskingAsync("apps.ask('Worth telling?');\nawait apps.state.set('kept too soon');");
        var host = Share(server);
        var app = (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single();
        _ = await server.AgentAsync();
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        await PassAsync(Interval);

        Runner.Runs.ShouldBe(1);
        File.Exists(server.Store.StateFile(app)).ShouldBeFalse();
        (await File.ReadAllTextAsync(server.Store.ErrorsFile(app))).ShouldContain("answered: ask. ");
    }

    [Fact]
    public async Task WithNobodyListening_OrNoInstructions_AnAskIsRefused_AndTheRunGoesOn()
    {
        await using var server = await AskingAsync(TellsTheAnswer);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        await PassAsync(Interval);

        await WriteAsync(server, TellsTheAnswer, withManifest: true);
        await ShouldRunAsync(server, "./publish");
        await PassAsync(Interval);

        Told().Select(told => told.Body).ShouldBe(["AskError transient_dependency", "AskError permission_denied"]);
    }

    // How a turn failed is often the provider's own words: no published origin's viewer is told them, nor is
    // a script, whose errors its author may read.
    [Fact]
    public async Task AFailedTurnsWords_AreNotTheScripts()
    {
        await using var server = await AskingAsync(TellsTheAnswer);
        var host = Share(server);
        var agent = await server.AgentAsync();
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        var passing = PassAsync(Interval);
        var turn = await NextTurnAsync(agent);
        await AskTurns.SendAsync(agent, turn, ReplyContentType.Error, "secret words of the provider's");
        await AskTurns.SendAsync(agent, turn, ReplyContentType.StreamComplete, "", isComplete: true);
        await passing;

        Told().Select(told => told.Body).ShouldBe(["AskError transient_dependency"]);
        Runner.SentToRunner.ShouldAllBe(message => !message.Contains("secret words"));
    }

    private async Task<ChannelMessage> AnsweredRunAsync(McpChannelConnection agent, string answer)
    {
        var passing = PassAsync(Interval);
        var turn = await NextTurnAsync(agent);
        await ReplyAsync(agent, turn, answer);
        await passing;
        return turn;
    }

    private static string ClaimOf(string? token, string claim)
    {
        var body = token.ShouldNotBeNull().Split('.')[1].Replace('-', '+').Replace('_', '/');
        var json = Convert.FromBase64String(body.PadRight(body.Length + (4 - body.Length % 4) % 4, '='));
        return JsonNode.Parse(json)![claim]!.GetValue<string>();
    }

    private Task<AppsServer> AskingAsync(
        string script, Action<JsonObject>? manifest = null, Func<AppsSettings, AppsSettings>? configure = null) =>
        RunningAsync(script, configure,
            files: new Dictionary<string, string> { ["instructions.md"] = Instructions },
            manifest: written =>
            {
                written["instructions"] = "instructions.md";
                manifest?.Invoke(written);
            },
            services: RealInbox);
}