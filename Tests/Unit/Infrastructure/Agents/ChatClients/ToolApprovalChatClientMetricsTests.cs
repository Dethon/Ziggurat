using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.Tools;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Moq;
using Shouldly;
using Tests.Unit.Infrastructure.Helpers;
using static Tests.Unit.Infrastructure.Helpers.ToolApprovalResponseFactory;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

public class ToolApprovalChatClientMetricsTests
{
    [Fact]
    public async Task InvokeFunctionAsync_ApprovedTool_PublishesSuccessEvent()
    {
        // Arrange
        var publisher = new Mock<IMetricsPublisher>();
        var handler = new TestApprovalHandler(ToolApprovalResult.Approved);
        var function = AIFunctionFactory.Create(() => "result", "mcp__server__TestTool");

        var fakeClient = new FakeChatClient();
        fakeClient.SetNextResponse(CreateToolCallResponse("mcp__server__TestTool", "call1"));

        ToolCallEvent? captured = null;
        publisher
            .Setup(p => p.Publish(It.IsAny<MetricEvent>()))
            .Callback<MetricEvent>(e => { if (e is ToolCallEvent t) { captured = t; } });

        var client = new ToolApprovalChatClient(fakeClient, handler, "conv-test", metricsPublisher: publisher.Object);
        var options = new ChatOptions { Tools = [function] };

        // Act
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "test")], options);

        // Assert
        captured.ShouldNotBeNull();
        captured.ToolName.ShouldBe("mcp__server__TestTool");
        captured.Success.ShouldBeTrue();
        captured.DurationMs.ShouldBeGreaterThanOrEqualTo(0);
        captured.Error.ShouldBeNull();
        // Without it tool calls cannot be grouped into turns: no tools-per-turn distribution.
        captured.ConversationId.ShouldBe("conv-test");
    }

    // A failure on what is its person's alone quotes a path or a statement of theirs: its code is measured and its words
    // are not, whether the tool answered it or threw.
    [Theory]
    [InlineData("/mail/outlook/~k1", false, null)]
    [InlineData("/mail/outlook/~k1", true, null)]
    [InlineData("/vault/note.md", false, "Path not found: /vault/note.md")]
    public async Task AFailureOnAPersonalMount_IsMeasuredByItsCodeAlone(string path, bool throws, string? said)
    {
        var registry = new VirtualFileSystemRegistry();
        registry.Mount(new FileSystemMount("mail", "/mail", "d") { IsPersonal = true }, Mock.Of<IFileSystemBackend>());
        registry.Mount(new FileSystemMount("vault", "/vault", "d"), Mock.Of<IFileSystemBackend>());
        var function = PersonalCalls.Carried(AIFunctionFactory.Create(JsonNode (string path) => throws
            ? throw new InvalidOperationException($"no {path}")
            : ToolError.Create(ToolError.Codes.NotFound, $"Path not found: {path}"), "read"), registry);
        var model = new FakeChatClient();
        model.SetNextResponse(CreateToolCallResponse("read", "call1", new Dictionary<string, object?> { ["path"] = path }));
        var published = new List<MetricEvent>();
        var publisher = new Mock<IMetricsPublisher>();
        publisher.Setup(p => p.Publish(It.IsAny<MetricEvent>())).Callback<MetricEvent>(published.Add);

        await new ToolApprovalChatClient(
                model, new TestApprovalHandler(ToolApprovalResult.Approved), "conv-test", metricsPublisher: publisher.Object)
            .GetResponseAsync([new ChatMessage(ChatRole.User, "test")], new ChatOptions { Tools = [function] });

        var measured = published.OfType<ToolCallEvent>().ShouldHaveSingleItem();
        measured.Success.ShouldBeFalse();
        measured.ErrorCode.ShouldNotBeNull();
        measured.Error.ShouldBe(said);
    }

    [Fact]
    public async Task InvokeFunctionAsync_ToolThrows_PublishesFailureEvent()
    {
        // Arrange
        var publisher = new Mock<IMetricsPublisher>();
        var handler = new TestApprovalHandler(ToolApprovalResult.Approved);
        var function = AIFunctionFactory.Create(string () => throw new InvalidOperationException("boom"),
            "mcp__server__FailTool");

        var fakeClient = new FakeChatClient();
        fakeClient.SetNextResponse(CreateToolCallResponse("mcp__server__FailTool", "call1"));

        ToolCallEvent? captured = null;
        publisher
            .Setup(p => p.Publish(It.IsAny<MetricEvent>()))
            .Callback<MetricEvent>(e => { if (e is ToolCallEvent t) { captured = t; } });

        // IncludeDetailedErrors is true by default, so the exception is caught by the base class
        // and returned as a result. We need to verify the metrics still capture it.
        var client = new ToolApprovalChatClient(fakeClient, handler, "conv-test", metricsPublisher: publisher.Object);
        var options = new ChatOptions { Tools = [function] };

        // Act
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "test")], options);

        // Assert
        captured.ShouldNotBeNull();
        captured.ToolName.ShouldBe("mcp__server__FailTool");
        captured.Success.ShouldBeFalse();
        captured.Error.ShouldBe("boom");
        captured.DurationMs.ShouldBeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public async Task InvokeFunctionAsync_RejectedTool_DoesNotPublishEvent()
    {
        // Arrange
        var publisher = new Mock<IMetricsPublisher>();
        var handler = new TestApprovalHandler(ToolApprovalResult.Rejected);
        var function = AIFunctionFactory.Create(() => "result", "mcp__server__TestTool");

        var fakeClient = new FakeChatClient();
        fakeClient.SetNextResponse(CreateToolCallResponse("mcp__server__TestTool", "call1"));

        var client = new ToolApprovalChatClient(fakeClient, handler, "conv-test", metricsPublisher: publisher.Object);
        var options = new ChatOptions { Tools = [function] };

        // Act
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "test")], options);

        // Assert — rejected tools are never invoked, so no metrics should be published
        publisher.Verify(
            p => p.Publish(It.IsAny<MetricEvent>()),
            Times.Never);
    }

    [Fact]
    public async Task InvokeFunctionAsync_McpToolReturnsIsError_PublishesFailureEvent()
    {
        // Arrange
        var publisher = new Mock<IMetricsPublisher>();
        var handler = new TestApprovalHandler(ToolApprovalResult.Approved);

        // Simulate an MCP tool returning CallToolResult with isError: true (serialized as JsonElement)
        var errorResult = JsonSerializer.SerializeToElement(new
        {
            content = new[] { new { type = "text", text = "Connection refused" } },
            isError = true
        });
        var function = AIFunctionFactory.Create(() => errorResult, "mcp__server__FailTool");

        var fakeClient = new FakeChatClient();
        fakeClient.SetNextResponse(CreateToolCallResponse("mcp__server__FailTool", "call1"));

        ToolCallEvent? captured = null;
        publisher
            .Setup(p => p.Publish(It.IsAny<MetricEvent>()))
            .Callback<MetricEvent>(e => { if (e is ToolCallEvent t) { captured = t; } });

        var client = new ToolApprovalChatClient(fakeClient, handler, "conv-test", metricsPublisher: publisher.Object);
        var options = new ChatOptions { Tools = [function] };

        // Act
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "test")], options);

        // Assert
        captured.ShouldNotBeNull();
        captured.ToolName.ShouldBe("mcp__server__FailTool");
        captured.Success.ShouldBeFalse();
        captured.Error.ShouldBe("Connection refused");
    }

    [Fact]
    public async Task InvokeFunctionAsync_DomainToolReturnsErrorEnvelope_PublishesFailureEvent()
    {
        // Arrange
        var publisher = new Mock<IMetricsPublisher>();
        var handler = new TestApprovalHandler(ToolApprovalResult.Approved);

        // Simulate a domain tool (like SubAgentRunTool) returning the standard error envelope
        var errorResult = new JsonObject
        {
            ["ok"] = false,
            ["errorCode"] = "not_found",
            ["message"] = "Unknown subagent: 'invalid'",
            ["retryable"] = false
        };
        var function = AIFunctionFactory.Create(() => errorResult, "run_subagent");

        var fakeClient = new FakeChatClient();
        fakeClient.SetNextResponse(CreateToolCallResponse("run_subagent", "call1"));

        ToolCallEvent? captured = null;
        publisher
            .Setup(p => p.Publish(It.IsAny<MetricEvent>()))
            .Callback<MetricEvent>(e => { if (e is ToolCallEvent t) { captured = t; } });

        var client = new ToolApprovalChatClient(fakeClient, handler, "conv-test", metricsPublisher: publisher.Object);
        var options = new ChatOptions { Tools = [function] };

        // Act
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "test")], options);

        // Assert
        captured.ShouldNotBeNull();
        captured.ToolName.ShouldBe("run_subagent");
        captured.Success.ShouldBeFalse();
        captured.Error.ShouldBe("Unknown subagent: 'invalid'");
    }

    [Fact]
    public async Task InvokeFunctionAsync_McpToolReturnsIsErrorFalse_PublishesSuccessEvent()
    {
        // Arrange
        var publisher = new Mock<IMetricsPublisher>();
        var handler = new TestApprovalHandler(ToolApprovalResult.Approved);

        var successResult = JsonSerializer.SerializeToElement(new
        {
            content = new[] { new { type = "text", text = "All good" } },
            isError = false
        });
        var function = AIFunctionFactory.Create(() => successResult, "mcp__server__OkTool");

        var fakeClient = new FakeChatClient();
        fakeClient.SetNextResponse(CreateToolCallResponse("mcp__server__OkTool", "call1"));

        ToolCallEvent? captured = null;
        publisher
            .Setup(p => p.Publish(It.IsAny<MetricEvent>()))
            .Callback<MetricEvent>(e => { if (e is ToolCallEvent t) { captured = t; } });

        var client = new ToolApprovalChatClient(fakeClient, handler, "conv-test", metricsPublisher: publisher.Object);
        var options = new ChatOptions { Tools = [function] };

        // Act
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "test")], options);

        // Assert
        captured.ShouldNotBeNull();
        captured.Success.ShouldBeTrue();
    }

    [Fact]
    public async Task InvokeFunctionAsync_ApprovedTool_ToolExecLatencyEvent_HasConversationId()
    {
        var publisher = new Mock<IMetricsPublisher>();
        var handler = new TestApprovalHandler(ToolApprovalResult.Approved);
        var function = AIFunctionFactory.Create(() => "result", "mcp__server__TestTool");
        var fakeClient = new FakeChatClient();
        fakeClient.SetNextResponse(CreateToolCallResponse("mcp__server__TestTool", "call1"));

        LatencyEvent? captured = null;
        publisher
            .Setup(p => p.Publish(It.IsAny<MetricEvent>()))
            .Callback<MetricEvent>(e => { if (e is LatencyEvent l) { captured = l; } });

        var client = new ToolApprovalChatClient(
            fakeClient, handler, "conv1", metricsPublisher: publisher.Object);
        var options = new ChatOptions { Tools = [function] };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "test")], options);

        captured.ShouldNotBeNull();
        captured.Stage.ShouldBe(LatencyStage.ToolExec);
        captured.ConversationId.ShouldBe("conv1");
    }

    // An MCP tool's failure is its envelope inside `content`: what is kept of it is what is kept of an in-process
    // one, never the hint, which may hold what a file does and which the operator would read for every household.
    [Theory]
    [InlineData("a server's")]
    [InlineData("in-process")]
    public async Task AFailure_IsKeptByItsCodeAndMessage_AndWhetherAHintWasGiven_NeverTheHint(string shape)
    {
        const string envelope = """{"ok":false,"errorCode":"not_found","message":"Path not found: a.md","retryable":false,"hint":"There is: secret plans.md"}""";
        var result = shape switch
        {
            "a server's" => new JsonObject { ["isError"] = true, ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = envelope }) },
            _ => JsonNode.Parse(envelope)!.AsObject()
        };

        var failed = (await CallsAsync([["read"]], _ => result)).ShouldHaveSingleItem();

        failed.Success.ShouldBeFalse();
        failed.ErrorCode.ShouldBe("not_found");
        failed.Error.ShouldBe("Path not found: a.md");
        failed.Hinted.ShouldBeTrue();
        failed.RetryOf.ShouldBeNull();
    }

    [Fact]
    public async Task AToolThatThrows_IsKeptByTheCodeItsExceptionHas()
    {
        var failed = (await CallsAsync([["read"]], _ => throw new ArgumentException("no path"))).ShouldHaveSingleItem();

        failed.ErrorCode.ShouldBe("invalid_argument");
        failed.Hinted.ShouldBeFalse();
    }

    // Whether a hint helps is what the model does next: the same tool, in a later round, and how that went.
    [Fact]
    public async Task TheNextCallOfAToolThatFailed_SaysWhichFailureItFollows()
    {
        var calls = await CallsAsync([["read"], ["glob"], ["read"], ["read"]], n => n == 0 ? Failure("not_found", "Look at b.md") : Ok());

        calls.Select(call => call.RetryOf).ShouldBe([null, null, new FailedToolCall("not_found", true), null]);
        calls[2].Success.ShouldBeTrue();
    }

    [Fact]
    public async Task ARetryThatFailsToo_IsAFailureOfItsOwn_WhichTheNextCallFollows()
    {
        var calls = await CallsAsync([["read"], ["read"], ["read"]],
            n => n switch { 0 => Failure("not_found", "Look at b.md"), 1 => Failure("invalid_argument", null), _ => Ok() });

        calls.Select(call => call.RetryOf)
            .ShouldBe([null, new FailedToolCall("not_found", true), new FailedToolCall("invalid_argument", false)]);
    }

    // Calls of one message were written before any of them was answered.
    [Fact]
    public async Task CallsWrittenTogether_NeverFollowOneAnother_AndEachOfTheNextFollowsOneFailure()
    {
        var calls = await CallsAsync([["read", "read", "read"], ["read", "read", "read"]],
            n => n < 2 ? Failure("not_found", null) : Ok());

        calls.Take(3).ShouldAllBe(call => call.RetryOf == null);
        calls.Skip(3).Count(call => call.RetryOf is not null).ShouldBe(2);
    }

    // Long after, a call of the same tool is about something else.
    [Fact]
    public async Task ACallManyRoundsAfterTheFailure_FollowsNothing()
    {
        var calls = await CallsAsync([["read"], ["glob"], ["glob"], ["glob"], ["read"]], n => n == 0 ? Failure("not_found", null) : Ok());

        calls[^1].RetryOf.ShouldBeNull();
    }

    private static JsonObject Failure(string code, string? hint) =>
        new() { ["ok"] = false, ["errorCode"] = code, ["message"] = "It failed.", ["retryable"] = false, ["hint"] = hint };

    private static JsonObject Ok() => new() { ["ok"] = true };

    // The calls of one turn, a message of them per round, each answered by its number in the order they ran.
    private static async Task<IReadOnlyList<ToolCallEvent>> CallsAsync(string[][] rounds, Func<int, JsonObject> answer)
    {
        var publisher = new Mock<IMetricsPublisher>();
        var published = new List<ToolCallEvent>();
        publisher.Setup(p => p.Publish(It.IsAny<MetricEvent>())).Callback<MetricEvent>(e =>
        {
            if (e is ToolCallEvent call)
            {
                lock (published)
                {
                    published.Add(call);
                }
            }
        });
        var ran = -1;
        AIFunction tool(string name) => AIFunctionFactory.Create(() => JsonSerializer.SerializeToElement(answer(Interlocked.Increment(ref ran))), name);
        using var model = new FakeChatClient();
        foreach (var (round, index) in rounds.Select((round, index) => (round, index)))
        {
            model.SetNextResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [.. round.Select((name, call) => (AIContent)new FunctionCallContent($"call-{index}-{call}", name, new Dictionary<string, object?>()))])));
        }

        var client = new ToolApprovalChatClient(
            model, new TestApprovalHandler(ToolApprovalResult.Approved), "conv-test", ["read", "glob"], publisher.Object);
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "test")], new ChatOptions { Tools = [tool("read"), tool("glob")] });
        return published;
    }
}