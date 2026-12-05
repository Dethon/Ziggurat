using System.Net;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Security;
using Domain.Tools;
using Infrastructure.Clients.Channels;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// A built app's page asks its assistant at /_ask on its own origin. The apps server settles the viewer
// and the app as for a read, sends the ask to the app's building agent as a turn on its own channel, and
// waits for the whole reply. The agent is played over MCP by its own channel connection, so everything
// asserted here crossed the wire both ways: the message the agent is sent, the reply as chunks, and the
// HTTP answer the page reads.
//   AppsAsksTests.cs            the turn an ask is: who may send it, its instructions, servers and model
//   AppsAsksTests.FollowUps.cs  a follow-up on the ask's conversation, and when that binding ends
//   AppsAsksTests.Body.cs       an ask's shape, and its schema both ways
//   AppsAsksTests.Failures.cs   a turn the agent refused, failed, ended empty or never ended
//   AppsAsksTests.Checks.cs     a check's ask: its call token, mocked writes, cap and deadline
//   AppsAsksTests.Caps.cs       the daily cap
//   AppsAsksTests.Images.cs     an ask's images: kept, fetched, refused and swept
//   AppsAsksTests.Helpers.cs    servers, manifests and the agent's side of a turn
public sealed partial class AppsAsksTests : IAsyncLifetime
{
    private const string Published = "Answer in one word, as the published app asks.";
    private const string Tree = "Answer in two words, as the app being edited asks.";

    private AppsServer _apps = null!;
    private McpChannelConnection _agent = null!;
    private string _id = null!;

    public async Task InitializeAsync()
    {
        _apps = await AppsServer.StartAsync();
        _agent = await _apps.AgentAsync();
        _id = await InstructedAppAsync(_apps);
    }

    public async Task DisposeAsync() => await _apps.DisposeAsync();

    [Fact]
    public async Task AnAsk_IsATurnOfTheBuildingAgent_ForTheViewer_AnsweredByTheLastMessagesText()
    {
        var host = _apps.Published("glucose", _id);
        var session = _apps.SessionFor(AppsServer.Her, host);

        var answer = _apps.AskAsync(host, """{"text":"How was my morning?"}""", session);
        var turn = await NextTurnAsync(_agent);

        turn.AgentId.ShouldBe("jonas");
        turn.Content.ShouldBe("How was my morning?");
        // What the agent believes: the session's own assertion. The principal is a label beside it.
        turn.Assertion.ShouldBe(AssertionOf(session, host));
        turn.Principal.ShouldBe(new Principal(AppChannels.Apps, AppsServer.Her.UserId, AppsServer.Her));
        turn.AppTurn.ShouldNotBeNull();
        turn.AppTurn.AppId.ShouldBe(_id);
        turn.AppTurn.Instructions.ShouldBe(Published);
        turn.AppTurn.Servers.ShouldBeEmpty();
        turn.TurnKey.ShouldNotBeNullOrWhiteSpace();
        ConversationIdentity.Parse(turn.ConversationId).ShouldNotBeNull();
        // No topic is asked for: an app's asks stay out of WebChat.
        turn.ReviewCopy.ShouldBeNull();
        // Neither a shape nor a model asked for: the agent's own, answering in text.
        turn.ResponseFormat.ShouldBeNull();
        turn.ConfigPatch.ShouldBeNull();

        await SendAsync(turn, ReplyContentType.Text, "Let me look.", "resp_1");
        await SendAsync(turn, ReplyContentType.Text, "Quiet", "resp_2");
        await SendAsync(turn, ReplyContentType.Text, "ly.", "resp_2");
        await SendAsync(turn, ReplyContentType.StreamComplete, "", "resp_2", isComplete: true);

        using var response = await answer;
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body.ToJsonString());
        body["text"]!.GetValue<string>().ShouldBe("Quietly.");
        body["conversation"]!.GetValue<string>().ShouldBe(turn.ConversationId);
        body.AsObject().ContainsKey("value").ShouldBeFalse();
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        response.Headers.GetValues("Content-Security-Policy").ShouldHaveSingleItem().ShouldContain("default-src 'none'");
    }

    // The published origin asks with the served commit's, so a tree edit changes nothing a viewer sees until
    // published.
    [Fact]
    public async Task ThePreview_AsksWithTheWorkingTreesInstructions()
    {
        var preview = _apps.Preview("glucose", _id);

        var answer = _apps.AskAsync(preview, """{"text":"Hi"}""", _apps.SessionFor(AppsServer.Her, preview));
        var turn = await NextTurnAsync(_agent);
        await ReplyAsync(turn, "Hello there.");

        turn.AppTurn!.Instructions.ShouldBe(Tree);
        (await answer).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // The published origin's are the served commit's, so a tree edit widens nothing until published.
    [Fact]
    public async Task TheServersAnAskMayUse_AreItsOriginsOwnManifests()
    {
        await _apps.CreateAsync(AppsServer.Her, "/glucose/app.json",
            Manifest("asks/glucose.md", asks: """["vault","sugary"]"""), overwrite: true);
        await _apps.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        await _apps.CreateAsync(AppsServer.Her, "/glucose/app.json",
            Manifest("asks/glucose.md", asks: """["vault","homeassistant"]"""), overwrite: true);

        var published = await ServersAskedFromAsync(_apps.Published("glucose", _id));
        var preview = await ServersAskedFromAsync(_apps.Preview("glucose", _id));

        published.ShouldBe(["vault", "sugary"]);
        preview.ShouldBe(["vault", "homeassistant"]);
    }

    // The servers its served manifest asks that the approval names, in the manifest's order, its author too:
    // a server approved but not asked is not offered, and an approval naming none grants none.
    [Fact]
    public async Task ASharedAppsAsks_AreGrantedOnlyTheServersAnOwnerApproved_ForEveryViewer()
    {
        await _apps.CreateAsync(AppsServer.Her, "/glucose/app.json",
            Manifest("asks/glucose.md", asks: """["vault","sugary"]"""), overwrite: true);
        await _apps.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        var host = _apps.Published("glucose", _id);
        _apps.Spaces.Share(AppsServer.Her.TenantId, _id,
            approved: new AppReach { Reads = ["/sugary"], Asks = ["homeassistant", "sugary"] });

        var hers = await ServersAskedFromAsync(host);
        var his = await ServersAskedFromAsync(host, AppsServer.Him);
        _apps.Spaces.Share(AppsServer.Her.TenantId, _id, approved: new AppReach { Reads = ["/sugary"] });
        var readsAlone = await ServersAskedFromAsync(host, AppsServer.Him);

        hers.ShouldBe(["sugary"]);
        his.ShouldBe(["sugary"]);
        readsAlone.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnUnsharedAppsAsks_AreGrantedTheWholeManifest()
    {
        await _apps.CreateAsync(AppsServer.Her, "/glucose/app.json",
            Manifest("asks/glucose.md", asks: """["vault","sugary"]"""), overwrite: true);
        await _apps.ExecAsync(AppsServer.Her, "/glucose", "./publish");

        (await ServersAskedFromAsync(_apps.Published("glucose", _id))).ShouldBe(["vault", "sugary"]);
    }

    // Whether the agent may be patched to it is the agent's to say.
    [Fact]
    public async Task TheModelAnAskNames_IsItsOriginsOwnManifests_SentAsTheConfigPatch()
    {
        await _apps.CreateAsync(AppsServer.Her, "/glucose/app.json",
            Manifest("asks/glucose.md", model: "z-ai/glm-5.3-flash"), overwrite: true);
        await _apps.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        await _apps.CreateAsync(AppsServer.Her, "/glucose/app.json",
            Manifest("asks/glucose.md", model: "openai/gpt-6-luna"), overwrite: true);

        var published = await TurnAskedFromAsync(_apps.Published("glucose", _id));
        var preview = await TurnAskedFromAsync(_apps.Preview("glucose", _id));

        published.ConfigPatch.ShouldBe(new AgentConfigPatch { Model = "z-ai/glm-5.3-flash" });
        preview.ConfigPatch.ShouldBe(new AgentConfigPatch { Model = "openai/gpt-6-luna" });
    }

    [Fact]
    public async Task AnAppWithoutInstructions_IsRefusedPermissionDenied_BeforeAnyTurn()
    {
        var id = AppsServer.IdIn(await _apps.AppAsync(AppsServer.Her, "plain"));
        await _apps.CreateAsync(AppsServer.Her, "/plain/index.html", "<h1>Plain</h1>");
        await _apps.ExecAsync(AppsServer.Her, "/plain", "./publish");
        var host = _apps.Published("plain", id);

        using var response = await _apps.AskAsync(host, """{"text":"Hi"}""", _apps.SessionFor(AppsServer.Her, host));

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.PermissionDenied);
        envelope["message"]!.GetValue<string>().ShouldContain("no instructions");
        await NothingAskedAsync();
    }

    // The preview never went through a publish, so its instructions are read as a publish would read them.
    [Theory]
    [InlineData(null, "are not a file of the app")]
    [InlineData("over", "are over the 16000 bytes")]
    public async Task ThePreviewsInstructions_ThatAreNoFileOrOverTheBound_AreRefusedNamingWhy(string? content, string words)
    {
        await _apps.CreateAsync(AppsServer.Her, "/glucose/app.json", Manifest("asks/other.md"), overwrite: true);
        if (content is not null)
        {
            await _apps.CreateAsync(AppsServer.Her, "/glucose/asks/other.md", new string('x', AppAsks.MaxInstructionsBytes + 1));
        }

        var preview = _apps.Preview("glucose", _id);

        using var response = await _apps.AskAsync(preview, """{"text":"Hi"}""", _apps.SessionFor(AppsServer.Her, preview));

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.PermissionDenied);
        envelope["message"]!.GetValue<string>().ShouldContain($"the instructions asks/other.md {words}");
        await NothingAskedAsync();
    }

    // Nobody signed in, a person who may not open the app, and another origin's page: nothing is sent for them.
    [Fact]
    public async Task AnAskByAnyoneWhoMayNotOpenTheApp_IsTheOne404_WhateverItsBody()
    {
        var host = _apps.Published("glucose", _id);
        var page = await _apps.GetAsync(host, "/missing.css", _apps.SessionFor(AppsServer.Him, host));

        using var signedOut = await _apps.AskAsync(host, """{"text":"Hi"}""", session: null);
        using var stranger = await _apps.AskAsync(host, """{"text":"Hi"}""", _apps.SessionFor(AppsServer.Him, host));
        using var strangerMalformed = await _apps.AskAsync(host, "not json", _apps.SessionFor(AppsServer.Him, host));
        using var foreign = await _apps.AskAsync(host, """{"text":"Hi"}""", _apps.SessionFor(AppsServer.Her, host),
            origin: $"https://other-abc123.{AppsServer.AppsDomain}");

        foreach (var answer in new[] { signedOut, stranger, strangerMalformed, foreign })
        {
            answer.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await answer.Content.ReadAsStringAsync()).ShouldBe(await page.Content.ReadAsStringAsync());
        }

        await NothingAskedAsync();
    }
}