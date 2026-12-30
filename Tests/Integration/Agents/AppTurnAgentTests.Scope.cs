using System.Text.Json.Nodes;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.Prompts;
using Domain.Security;
using Domain.Skills;
using Moq;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Agents;

public sealed partial class AppTurnAgentTests
{
    [Fact]
    public async Task AnAsk_IsSentTheAppsInstructions_WithNoPersona_NoTools_NoSkills_AndNoMemory()
    {
        var (apps, chat) = await RunAsync(Ask(), Chat());

        var ordinary = RequestFor(ChatText);
        ordinary.SystemPrompt.ShouldNotBeNull().ShouldContain("You are Jonas.");
        ordinary.SystemPrompt.ShouldContain("ALWAYS-SIGN-AS-JONAS");
        ordinary.SystemPrompt.ShouldContain("## Memory System");
        ordinary.SystemPrompt.ShouldContain("## Subagent Delegation");
        ordinary.SystemPrompt.ShouldContain("`/sugary`");
        ordinary.SystemPrompt.ShouldContain("<skill>");
        ordinary.SystemPrompt.ShouldContain("## User Context");
        ordinary.SystemPrompt.ShouldContain("VOICE RULES");
        ordinary.Body.ToJsonString().ShouldContain("Offline household servers: vault.");
        ordinary.ToolNames.ShouldContain(SkillLoadTool.Name);
        ordinary.ToolNames.ShouldContain(n => n.StartsWith("domain__filesystem__", StringComparison.Ordinal));
        ordinary.ToolNames.ShouldContain(n => n.StartsWith("domain__memory__", StringComparison.Ordinal));
        ordinary.ToolNames.ShouldContain(n => n.StartsWith("domain__subagents__", StringComparison.Ordinal));
        ordinary.ToolNames.ShouldContain(global::Domain.Tools.Ask.AskPersonTool.Callable);
        ordinary.Body.ToJsonString().ShouldContain(Remembered);

        var ask = RequestFor(AskText);
        var prompt = ask.SystemPrompt.ShouldNotBeNull();
        prompt.ShouldStartWith(CoreDirectivePrompt.Instructions);
        prompt.ShouldContain(Instructions);
        prompt.ShouldContain("Today is");
        prompt.ShouldNotContain("You are Jonas");
        prompt.ShouldNotContain("ALWAYS-SIGN-AS-JONAS");
        prompt.ShouldNotContain("## Memory System");
        prompt.ShouldNotContain("## Subagent Delegation");
        prompt.ShouldNotContain("## User Context");
        prompt.ShouldNotContain("VOICE RULES");
        prompt.ShouldNotContain("`/sugary`");
        prompt.ShouldNotContain("<skill>");
        prompt.ShouldNotContain("load_skill");
        (ask.Body["tools"] as JsonArray ?? []).ShouldBeEmpty($"tools went out: {ask.Body["tools"]?.ToJsonString()}");
        ask.Body.ToJsonString().ShouldNotContain(Remembered);
        ask.Body.ToJsonString().ShouldNotContain("Offline household servers");

        // Answered on its own channel, and nowhere else.
        string.Concat(apps.SentReplies.Where(r => r.TurnKey == "ask-turn").Select(r => r.Content)).ShouldNotBeEmpty();
        apps.SentReplies.Last().ContentType.ShouldBe(ReplyContentType.StreamComplete);
        chat.CreatedConversations.ShouldBeEmpty();

        // Recalled for and extracted from the ordinary turn alone; no judge asked which skill the ask needs.
        _embeddings.Verify(e => e.GenerateEmbeddingAsync(It.Is<string>(s => s.Contains(AskText)), It.IsAny<CancellationToken>()), Times.Never);
        _extractions.Complete();
        (await _extractions.ReadAllAsync(CancellationToken.None).ToListAsync())
            .ShouldHaveSingleItem().ConversationId.ShouldBe("chat-1");
        // A loaded run once asked no judge and said nothing why: a preload not asked publishes nothing, one
        // that failed publishes an error and warns.
        _judge.Asked.Select(r => r.Caller.ConversationId).ShouldBe(["chat-1"],
            $"preloads [{string.Join(", ", Published.OfType<SkillPreloadEvent>().Select(e => e.Outcome))}];"
            + $" warnings [{string.Join(" | ", _warnings.Messages)}]");
    }

    [Fact]
    public async Task AnAsk_DialsNoneOfTheAgentsServers_SoOneThatIsDownCostsItNothing()
    {
        var (apps, _) = await RunAsync(Jonas() with { McpServerEndpoints = [DeadEnd.Url("/mcp")] }, Ask());

        apps.SentReplies.ShouldNotContain(r => r.ContentType == ReplyContentType.Error);
        string.Concat(apps.SentReplies.Select(r => r.Content)).ShouldNotBeEmpty();
        RequestFor(AskText).SystemPrompt.ShouldNotBeNull().ShouldContain(Instructions);
    }

    // An ask's servers are the building agent's that the app declared (tools, mounts, skills, prompts) and
    // nothing else of the agent: no workers, memory or undeclared server. A declared one it does not dial is absent.
    [Fact]
    public async Task EachAsk_IsOfferedOnlyItsDeclaredServers_AndALaterAskWithFewerIsOfferedFewer()
    {
        var (apps, _) = await RunAsync(
            Jonas() with { McpServerEndpoints = [_server.Endpoint, KitName, "vault"] },
            Chat(),
            Ask("Both servers", [KitName, "sugary", "vault", "not-the-agents"], "ask-a"),
            Ask("The kit alone", [KitName], "ask-b"),
            Ask("Nothing at all", [], "ask-c"));

        var ordinary = RequestFor(ChatText);
        ordinary.SystemPrompt.ShouldNotBeNull().ShouldContain("`/sugary`");
        ordinary.ToolNames.ShouldContain($"mcp__{Kit}__whoami");
        ordinary.ToolNames.ShouldContain(n => n.StartsWith("domain__memory__", StringComparison.Ordinal));
        ordinary.ToolNames.ShouldContain(n => n.StartsWith("domain__subagents__", StringComparison.Ordinal));

        var both = RequestFor("Both servers");
        both.ToolNames.ShouldContain($"mcp__{Kit}__whoami");
        both.ToolNames.ShouldContain(n => n.StartsWith("domain__filesystem__", StringComparison.Ordinal));
        both.ToolNames.ShouldContain(SkillLoadTool.Name);
        both.ToolNames.ShouldNotContain(n => n.StartsWith("domain__memory__", StringComparison.Ordinal));
        both.ToolNames.ShouldNotContain(n => n.StartsWith("domain__subagents__", StringComparison.Ordinal));
        var bothPrompt = both.SystemPrompt.ShouldNotBeNull();
        bothPrompt.ShouldContain("`/machine`");
        bothPrompt.ShouldContain("`/sugary`");
        bothPrompt.ShouldContain("<skill>");
        bothPrompt.ShouldContain(Instructions);
        bothPrompt.ShouldNotContain("You are Jonas");
        bothPrompt.ShouldNotContain("## Memory System");
        bothPrompt.ShouldNotContain("## Subagent Delegation");
        // A declared household server that is offline is named so, as on any turn.
        both.Body.ToJsonString().ShouldContain("Offline household servers: vault.");

        var kit = RequestFor("The kit alone");
        kit.ToolNames.ShouldContain($"mcp__{Kit}__whoami");
        kit.ToolNames.ShouldContain(n => n.StartsWith("domain__filesystem__", StringComparison.Ordinal));
        kit.ToolNames.ShouldNotContain(SkillLoadTool.Name);
        var kitPrompt = kit.SystemPrompt.ShouldNotBeNull();
        kitPrompt.ShouldContain("`/machine`");
        kitPrompt.ShouldNotContain("`/sugary`");
        kitPrompt.ShouldNotContain("<skill>");
        kit.Body.ToJsonString().ShouldNotContain("Offline household servers");

        var none = RequestFor("Nothing at all");
        (none.Body["tools"] as JsonArray ?? []).ShouldBeEmpty($"tools went out: {none.Body["tools"]?.ToJsonString()}");
        none.SystemPrompt.ShouldNotBeNull().ShouldNotContain("`/machine`");

        apps.SentReplies.ShouldNotContain(r => r.ContentType == ReplyContentType.Error);
    }

    // A shared server by its `sharedServers` key, a household's by its own name: tool qualifiers spell the
    // deployment's hosts and ports, and would break a published app when those move.
    [Fact]
    public async Task AnAsk_DeclaresServersByTheirConfiguredNames_NeverByTheNamesTheirToolsCarry()
    {
        var (apps, _) = await RunAsync(
            Jonas() with { McpServerEndpoints = [_server.Endpoint, KitName] },
            Ask("By their names", ["sugary", KitName], "ask-a"),
            Ask("By what their tools carry", [Sugary, Kit], "ask-b"));

        var named = RequestFor("By their names");
        named.SystemPrompt.ShouldNotBeNull().ShouldContain("`/sugary`");
        named.ToolNames.ShouldContain($"mcp__{Kit}__whoami");

        var qualified = RequestFor("By what their tools carry");
        (qualified.Body["tools"] as JsonArray ?? []).ShouldBeEmpty($"tools went out: {qualified.Body["tools"]?.ToJsonString()}");
        qualified.SystemPrompt.ShouldNotBeNull().ShouldNotContain("`/sugary`");

        apps.SentReplies.ShouldNotContain(r => r.ContentType == ReplyContentType.Error);
    }

    // An ask is told of its declared servers' files alone, and has no summary to say where else to look.
    [Fact]
    public async Task AnAsk_DoesNotReachItsConversationAsFiles()
    {
        _model.Script(FakeOpenRouter.CallingToolNamed("domain__filesystem__file_read", """{"filePath":"/conversation/0001.md"}"""));

        await RunAsync(Ask(servers: ["sugary"]));

        var answered = _model.Requests[^1].ToolOutputs.ShouldHaveSingleItem();
        answered.ShouldContain("No filesystem mounted");
        answered.ShouldContain("/sugary");
        answered.ShouldNotContain("(conversation)");
    }

    [Fact]
    public async Task AnAsksUsage_IsCountedOnTheAppsChannel_UnderTheViewer_NamingTheApp()
    {
        await RunAsync(Ask());

        var usage = Published.OfType<TokenUsageEvent>().ShouldHaveSingleItem();
        usage.Channel.ShouldBe(AppChannels.Apps);
        usage.AppId.ShouldBe(_app.AppId);
        usage.UserId.ShouldBe(_viewer.UserId);
        usage.TenantId.ShouldBe(Household);
        usage.AgentId.ShouldBe("jonas");
    }

    [Fact]
    public async Task AnOrdinaryTurnsUsage_NamesItsChannel_AndNoApp()
    {
        await RunAsync(Chat());

        var usage = Published.OfType<TokenUsageEvent>().ShouldHaveSingleItem();
        usage.Channel.ShouldBe(ChannelIds.SignalR);
        usage.AppId.ShouldBeNull();
    }
}