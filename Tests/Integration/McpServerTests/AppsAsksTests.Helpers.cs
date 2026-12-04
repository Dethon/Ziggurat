using System.Net;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Tools;
using Infrastructure.Clients.Channels;
using McpServerApps.Asks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

public sealed partial class AppsAsksTests
{
    private static readonly DateTimeOffset _capStart = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);

    // A server whose asks are capped at so many a day, counted on the clock given (the counts' alone: the
    // server's own stays real, so an agent polling in real time never looks gone), over a copy of a volume.
    private static Task<AppsServer> CappedAsync(int cap, TimeProvider clock, string? from = null) =>
        AppsServer.StartAsync(
            configure: settings =>
            {
                if (from is not null)
                {
                    CopyDirectory(from, settings.StoragePath);
                }

                return settings with { Asks = settings.Asks with { DailyCap = cap } };
            },
            services: s => s.AddSingleton(sp => ActivatorUtilities.CreateInstance<AskCounts>(sp, clock)));

    private static async Task AnsweredAsync(AppsServer apps, McpChannelConnection agent, string host, string session)
    {
        var answer = apps.AskAsync(host, """{"text":"How was my morning?"}""", session);
        await ReplyAsync(agent, await NextTurnAsync(agent), "Quietly.");
        using var response = await answer;
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private static async Task ShouldBeCappedAsync(HttpResponseMessage response, int limit, DateTimeOffset? freesAt)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests, body);
        var envelope = JsonNode.Parse(body)!;
        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.QuotaExceeded);
        envelope["retryable"]!.GetValue<bool>().ShouldBeFalse();
        envelope["message"]!.GetValue<string>().ShouldContain($"daily limit of {limit} asks");
        if (freesAt is { } at)
        {
            envelope[AppAsks.FreesAtField]!.GetValue<DateTimeOffset>().ShouldBe(at);
        }
        else
        {
            envelope.AsObject().ContainsKey(AppAsks.FreesAtField).ShouldBeFalse();
        }
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
    }

    private const string CarbsSchema =
        """{"type":"object","properties":{"grams":{"type":"number","minimum":0}},"required":["grams"],"additionalProperties":false}""";

    private const string AskForCarbs = """{"text":"Bread","schema":{"name":"carbs","schema":""" + CarbsSchema + "}}";

    private static string Manifest(string instructions, string asks = "[]", string? model = null) =>
        $$"""{"name":"Glucose today","accentColor":"#e9601f","description":"My glucose today.","instructions":"{{instructions}}","asks":{{asks}}{{(model is null ? "" : $",\"model\":\"{model}\"")}}}""";

    // An ask of the text with a schema of exactly so many bytes, padded in its description.
    private static string AskWithSchemaOf(string text, int bytes)
    {
        const string around = """{"type":"object","description":""}""";
        var schema = around.Insert(around.Length - 2, new string('x', bytes - around.Length));
        return new JsonObject
        {
            ["text"] = text,
            ["schema"] = new JsonObject { ["name"] = "padded", ["schema"] = JsonNode.Parse(schema) }
        }.ToJsonString();
    }

    private async Task<IReadOnlyList<string>> ServersAskedFromAsync(string host, Account? viewer = null) =>
        (await TurnAskedFromAsync(host, viewer)).AppTurn!.Servers;

    private async Task<ChannelMessage> TurnAskedFromAsync(string host, Account? viewer = null)
    {
        var answer = _apps.AskAsync(host, """{"text":"Hi"}""", _apps.SessionFor(viewer ?? AppsServer.Her, host));
        var turn = await NextTurnAsync(_agent);
        await ReplyAsync(turn, "Hello there.");
        (await answer).StatusCode.ShouldBe(HttpStatusCode.OK);
        return turn;
    }

    // An app whose published instructions are Published, and its tree's since edited to Tree.
    private static async Task<string> InstructedAppAsync(AppsServer apps, string slug = "glucose", Account? author = null)
    {
        var person = author ?? AppsServer.Her;
        var id = AppsServer.IdIn(await apps.AppAsync(person, slug));
        await apps.CreateAsync(person, $"/{slug}/app.json", Manifest("asks/glucose.md"), overwrite: true);
        await apps.CreateAsync(person, $"/{slug}/index.html", "<h1>Glucose</h1>");
        await apps.CreateAsync(person, $"/{slug}/asks/glucose.md", Published);
        await apps.ExecAsync(person, $"/{slug}", "./publish");
        await apps.CreateAsync(person, $"/{slug}/asks/glucose.md", Tree, overwrite: true);
        return id;
    }

    private static string FollowUp(string conversation, string text) =>
        new JsonObject { ["text"] = text, ["conversation"] = conversation }.ToJsonString();

    // The conversation a first ask from this session opened, its turn answered.
    private static async Task<string> OpenedAsync(AppsServer apps, McpChannelConnection agent, string host, string session)
    {
        var answer = apps.AskAsync(host, """{"text":"How was my morning?"}""", session);
        await ReplyAsync(agent, await NextTurnAsync(agent), "Quietly.");
        return await ConversationOfAsync(await answer);
    }

    private static async Task<string> ConversationOfAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
            return JsonNode.Parse(body)!["conversation"]!.GetValue<string>();
        }
    }

    private static async Task ShouldBeExpiredAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.Gone, body);
        var envelope = JsonNode.Parse(body)!;
        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.ConversationExpired);
        envelope["retryable"]!.GetValue<bool>().ShouldBeFalse();
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
    }

    private static void CopyDirectory(string from, string to) =>
        Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories).ToList().ForEach(file =>
        {
            var copy = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy, overwrite: true);
        });

    private string AssertionOf(string session, string host) =>
        _apps.Sessions.Find(session, AppOrigin.Parse(host, AppsServer.AppsDomain)!)!.Proof
            .ShouldBeOfType<global::McpServerApps.Serving.ViewerProof.Assertion>().Token;

    private Task NothingAskedAsync() => NothingAskedAsync(_agent);

    private static async Task NothingAskedAsync(McpChannelConnection agent)
    {
        using var settled = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        await Should.ThrowAsync<OperationCanceledException>(async () => await agent.Messages.FirstAsync(settled.Token));
    }

    private static Task<ChannelMessage> NextTurnAsync(McpChannelConnection agent) => AskTurns.NextTurnAsync(agent);

    private Task ReplyAsync(ChannelMessage turn, string text) => ReplyAsync(_agent, turn, text);

    private static Task ReplyAsync(McpChannelConnection agent, ChannelMessage turn, string text) =>
        AskTurns.ReplyAsync(agent, turn, text);

    private Task SendAsync(
        ChannelMessage turn, ReplyContentType type, string content, string messageId = "resp_2", bool isComplete = false) =>
        AskTurns.SendAsync(_agent, turn, type, content, messageId, isComplete);
}