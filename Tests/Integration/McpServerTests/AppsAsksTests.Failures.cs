using System.Net;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Exceptions;
using Domain.Monitor;
using Domain.Tools;
using McpServerApps.Asks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

public sealed partial class AppsAsksTests
{
    // The refusal's sentence is the message: a standing refusal permission_denied, an unreadable household
    // worth asking again. Anything else the agent reported is the exception it caught, kept from the page.
    [Theory]
    [InlineData("agent-gone", ToolError.Codes.PermissionDenied, "'jonas'")]
    [InlineData("apps-off", ToolError.Codes.PermissionDenied, "Built apps are not turned on")]
    [InlineData("unchecked", ToolError.Codes.TransientDependency, "could not be checked")]
    [InlineData("provider", ToolError.Codes.TransientDependency, "could not answer this ask")]
    public async Task ATurnTheAgentRefusedOrFailed_IsTheAppsEnvelope(string refusal, string code, string words)
    {
        var host = _apps.Published("glucose", _id);
        var reason = refusal switch
        {
            "agent-gone" => RefusalAnswers.AgentGone("jonas"),
            "apps-off" => RefusalAnswers.AppsOff,
            "unchecked" => RefusalAnswers.Unchecked,
            _ => "Provider returned 402: {\"error\":\"credits\"}"
        };

        var answer = _apps.AskAsync(host, """{"text":"Hi"}""", _apps.SessionFor(AppsServer.Her, host));
        var turn = await NextTurnAsync(_agent);
        await SendAsync(turn, ReplyContentType.Error, reason);
        await SendAsync(turn, ReplyContentType.StreamComplete, "", isComplete: true);

        using var response = await answer;
        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var body = await response.Content.ReadAsStringAsync();
        var envelope = JsonNode.Parse(body)!;
        envelope["errorCode"]!.GetValue<string>().ShouldBe(code);
        envelope["message"]!.GetValue<string>().ShouldContain(words);
        body.ShouldNotContain("credits");
    }

    // An ask whose model stopped on calls nobody could approve ends so; the hint tells a check's author what
    // to change.
    [Fact]
    public async Task ATurnEndingWithNoText_IsNoAnswer_NamingCallsNobodyCouldApprove()
    {
        var preview = _apps.Preview("glucose", _id);

        var answer = _apps.AskAsync(preview, """{"text":"Hi"}""", _apps.SessionFor(AppsServer.Her, preview));
        var turn = await NextTurnAsync(_agent);
        await SendAsync(turn, ReplyContentType.StreamComplete, "", isComplete: true);

        using var response = await answer;
        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.TransientDependency);
        envelope["message"]!.GetValue<string>().ShouldContain("no answer");
        envelope["hint"]!.GetValue<string>().ShouldContain("approval");
    }

    // Often the provider's own body, a strict schema it refused among them, so a check can say why.
    [Fact]
    public async Task AFailedTurnsWords_RideOnThePreviewAlone()
    {
        const string said = "An error occurred: Provider returned 400: {\"error\":\"invalid schema: 'minimum' is not supported\"}";

        async Task<JsonNode> failedFromAsync(string host)
        {
            var answer = _apps.AskAsync(host, """{"text":"Hi"}""", _apps.SessionFor(AppsServer.Her, host));
            var turn = await NextTurnAsync(_agent);
            await SendAsync(turn, ReplyContentType.Error, said);
            await SendAsync(turn, ReplyContentType.StreamComplete, "", isComplete: true);
            using var response = await answer;
            response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
            return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        }

        var previewed = await failedFromAsync(_apps.Preview("glucose", _id));
        var published = await failedFromAsync(_apps.Published("glucose", _id));

        previewed["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.TransientDependency);
        previewed[AppAsks.FailureField]!.GetValue<string>().ShouldBe(said);
        published.AsObject().ContainsKey(AppAsks.FailureField).ShouldBeFalse();
        published.ToJsonString().ShouldNotContain("invalid schema");
    }

    // A refused schema fails alike however often it is asked.
    [Fact]
    public async Task AProviderRefusingTheSchema_IsNoRetry_AndItsWordsRideOnThePreviewAlone()
    {
        var said = TurnFailure.Answer(new ResponseFormatRefusedException("HTTP 400 (: ) Invalid JSON schema at \"#/properties/a/type\""));

        async Task<JsonNode> failedFromAsync(string host)
        {
            var answer = _apps.AskAsync(host, """{"text":"Hi"}""", _apps.SessionFor(AppsServer.Her, host));
            var turn = await NextTurnAsync(_agent);
            await SendAsync(turn, ReplyContentType.Error, said);
            await SendAsync(turn, ReplyContentType.StreamComplete, "", isComplete: true);
            using var response = await answer;
            response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
            return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        }

        var previewed = await failedFromAsync(_apps.Preview("glucose", _id));
        var published = await failedFromAsync(_apps.Published("glucose", _id));

        previewed["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InvalidArgument);
        previewed["retryable"]!.GetValue<bool>().ShouldBeFalse();
        previewed[AppAsks.FailureField]!.GetValue<string>().ShouldBe(said);
        published["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InvalidArgument);
        published.AsObject().ContainsKey(AppAsks.FailureField).ShouldBeFalse();
        published.ToJsonString().ShouldNotContain("Invalid JSON schema");
    }

    // Naming the agent, since the agent groups an app's messages under it.
    [Fact]
    public async Task ATurnThatOutlivesTheWait_IsCancelledNamingTheAgent_AndThePageToldItTimedOut()
    {
        var clock = new ArmedClock();
        await using var apps = await AppsServer.StartAsync(services: s =>
            s.AddSingleton(sp => ActivatorUtilities.CreateInstance<AgentAsks>(sp, (TimeProvider)clock)));
        var agent = await apps.AgentAsync();
        var id = await InstructedAppAsync(apps);
        var host = apps.Published("glucose", id);

        var answer = apps.AskAsync(host, """{"text":"Hi"}""", apps.SessionFor(AppsServer.Her, host));
        var turn = await NextTurnAsync(agent);
        await clock.AdvancePastAsync(apps.Settings.Asks.Timeout);

        using var response = await answer;
        response.StatusCode.ShouldBe(HttpStatusCode.GatewayTimeout);
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!["errorCode"]!.GetValue<string>()
            .ShouldBe(ToolError.Codes.Timeout);
        var cancel = await NextTurnAsync(agent);
        cancel.Sender.ShouldBe(ChannelProtocol.SystemSender);
        cancel.ConversationId.ShouldBe(turn.ConversationId);
        cancel.AgentId.ShouldBe("jonas");
    }

    [Fact]
    public async Task APageThatGivesUp_CancelsTheTurn_NamingTheAgent()
    {
        var host = _apps.Published("glucose", _id);
        using var giveUp = new CancellationTokenSource();

        var answer = _apps.AskAsync(host, """{"text":"Hi"}""", _apps.SessionFor(AppsServer.Her, host), ct: giveUp.Token);
        var turn = await NextTurnAsync(_agent);
        await giveUp.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(answer);
        var cancel = await NextTurnAsync(_agent);
        cancel.Sender.ShouldBe(ChannelProtocol.SystemSender);
        cancel.ConversationId.ShouldBe(turn.ConversationId);
        cancel.AgentId.ShouldBe("jonas");
    }

    // Answered at once, never buffered for an agent that may never come.
    [Fact]
    public async Task AnAskNobodyIsListeningFor_IsUnavailable()
    {
        await using var apps = await AppsServer.StartAsync();
        var id = await InstructedAppAsync(apps);
        var host = apps.Published("glucose", id);

        using var response = await apps.AskAsync(host, """{"text":"Hi"}""", apps.SessionFor(AppsServer.Her, host));

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.TransientDependency);
        envelope["retryable"]!.GetValue<bool>().ShouldBeTrue();
    }
}