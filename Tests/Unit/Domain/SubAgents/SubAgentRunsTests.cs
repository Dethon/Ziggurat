using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.DTOs;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Domain.Tools;
using Domain.Tools.SubAgents;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.SubAgents;

// A run as it is streamed, kept and continued.
public class SubAgentRunsTests
{
    private static readonly SubAgentDefinition _profile = new() { Id = "researcher", Name = "Researcher", McpServerEndpoints = [] };

    private static readonly AgentKey _parent = new("100:200", "jack");

    private readonly ScriptedWorker _worker = new();

    // The run each worker was built for, as the tool named it to whatever builds one.
    private readonly List<WorkerRunKey?> _builtFor = [];

    private SubAgentRunTool Tool(AgentKey? runsKeptUnder) => new(
        new SubAgentRegistryOptions { SubAgents = [_profile] },
        new FeatureConfig(SubAgentFactory: Build, RunsKeptUnder: runsKeptUnder));

    private DisposableAgent Build(SubAgentDefinition profile, WorkerRunKey? run)
    {
        _builtFor.Add(run);
        return _worker;
    }

    private static AIFunctionArguments Called(string callId, List<AgentResponseUpdate>? heard = null) => new()
    {
        Context = new Dictionary<object, object?>
        {
            [WorkerActivity.ContextKey] = new WorkerActivity(callId, heard is null ? null : heard.Add)
        }
    };

    [Fact]
    public async Task WhatTheWorkerDoes_IsSaidUnderTheCallThatRanIt_AsItHappens()
    {
        List<AgentResponseUpdate> heard = [];
        _worker.Says(
            new TextReasoningContent("looking"),
            new FunctionCallContent("w1", "glob", new Dictionary<string, object?>()),
            new FunctionResultContent("w1", "a.txt"),
            new TextContent("found a.txt"));

        var result = await Tool(_parent).RunAsync("researcher", "find it", arguments: Called("call-1", heard));

        result["result"]!.GetValue<string>().ShouldBe("found a.txt");
        var said = heard.SelectMany(u => u.Contents).Cast<WorkerActivityContent>().ToList();
        said.ShouldAllBe(c => c.CallId == "call-1");
        var steps = WorkerStep.Upsert(null, said.SelectMany(c => c.Steps));
        steps.Select(s => s.At).ShouldBe([0, 1]);
        steps[0].Reasoning.ShouldBe("looking");
        steps[1].Tool.ShouldNotBeNull().Result.ShouldBe("a.txt");
    }

    // The worker's client says its run is being summarised beside the worker's own reply; the call that
    // runs the worker says it on, as a mark on the worker's call, and none of it is the call's answer.
    [Fact]
    public async Task ARunSummarisedWhileTheWorkerIsAtWork_IsSaidUnderTheCallThatRanIt()
    {
        List<AgentResponseUpdate> heard = [];
        _worker.Says(
            new FunctionCallContent("w1", "glob", new Dictionary<string, object?>()),
            new FunctionResultContent("w1", "a.txt"),
            new ConversationCompactedContent("w1", new CompactionMark(212_000)),
            new ConversationCompactedContent("w1", new CompactionMark(212_000, 31_000)),
            new TextContent("found a.txt"));

        var result = await Tool(_parent).RunAsync("researcher", "find it", arguments: Called("call-1", heard));

        result["result"]!.GetValue<string>().ShouldBe("found a.txt");
        var steps = WorkerStep.Upsert(null, heard.SelectMany(u => u.Contents).Cast<WorkerActivityContent>().SelectMany(c => c.Steps));
        var call = steps.ShouldHaveSingleItem().Tool.ShouldNotBeNull();
        call.Result.ShouldBe("a.txt");
        call.Compacted.ShouldBe(new CompactionMark(212_000, 31_000));
    }

    [Fact]
    public async Task AKeptRun_IsKeptUnderItsParentsConversation_AndNamedInTheAnswer()
    {
        _worker.Says(new TextContent("done"));

        var result = await Tool(_parent).RunAsync("researcher", "find it", arguments: Called("call-1"));

        var runId = result["runId"].ShouldNotBeNull().GetValue<string>();
        _worker.OpenedUnder.ShouldBe(new WorkerRunKey(_parent, runId).ToString());
        _worker.Asked.ShouldHaveSingleItem().GetWorkerCallId().ShouldBe("call-1");
    }

    // What builds a worker is told the run it is for, a new one and one carried on alike: the run is
    // read through a summary of its own, kept beside it, which the worker's client must be able to find.
    [Fact]
    public async Task AWorker_IsBuiltForTheRunItIsKeptAs()
    {
        _worker.Says(new TextContent("done"));
        var started = await Tool(_parent).RunAsync("researcher", "find it", arguments: Called("call-1"));
        _worker.Kept = [new ChatMessage(ChatRole.User, "find it"), new ChatMessage(ChatRole.Assistant, "done")];

        await Tool(_parent).RunAsync("researcher", "any more?", runId: "0a1b2c3d", arguments: Called("call-2"));

        _builtFor.ShouldBe(
        [
            new WorkerRunKey(_parent, started["runId"]!.GetValue<string>()), new WorkerRunKey(_parent, "0a1b2c3d")
        ]);
    }

    [Fact]
    public async Task ARunNamedAgain_IsContinuedWhereItWasKept()
    {
        _worker.Kept = [new ChatMessage(ChatRole.User, "find it"), new ChatMessage(ChatRole.Assistant, "found a.txt")];
        _worker.Says(new TextContent("and b.txt"));

        var result = await Tool(_parent).RunAsync("researcher", "any more?", runId: "0a1b2c3d", arguments: Called("call-2"));

        result["status"]!.GetValue<string>().ShouldBe("completed");
        result["runId"]!.GetValue<string>().ShouldBe("0a1b2c3d");
        _worker.OpenedUnder.ShouldBe(new WorkerRunKey(_parent, "0a1b2c3d").ToString());
    }

    // The usual thing to do with a worker that stopped before it was done, so it asks for no wording: a parent
    // that had to write some told its worker to wrap up instead.
    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task ARunNamedAgainWithNoPrompt_IsToldToCarryOnWithItsTask(string? prompt)
    {
        _worker.Kept = [new ChatMessage(ChatRole.User, "find it"), new ChatMessage(ChatRole.Assistant, "found a.txt, and")];
        _worker.Says(new TextContent("b.txt"));

        var result = await Tool(_parent).RunAsync("researcher", prompt, runId: "0a1b2c3d", arguments: Called("call-2"));

        result["status"]!.GetValue<string>().ShouldBe("completed");
        _worker.Asked.ShouldHaveSingleItem().Text.ShouldBe(SubAgentRunTool.CarryOnPrompt);
    }

    [Fact]
    public async Task ANewRunWithNoPrompt_IsRefused_AndNoWorkerIsBuilt()
    {
        var result = await Tool(_parent).RunAsync("researcher", arguments: Called("call-1"));

        result["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InvalidArgument);
        _builtFor.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("0a1b2c3d")]
    [InlineData("not:a:run")]
    public async Task ARunNothingKept_IsRefused_AndNoWorkerRuns(string runId)
    {
        var result = await Tool(_parent).RunAsync("researcher", "any more?", runId: runId, arguments: Called("call-2"));

        result["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.ConversationExpired);
        _worker.Asked.ShouldBeEmpty();
    }

    [Fact]
    public async Task WhereNoRunIsKept_TheAnswerNamesNone_AndNoneCanBeContinued()
    {
        _worker.Says(new TextContent("done"));

        var first = await Tool(null).RunAsync("researcher", "find it", arguments: Called("call-1"));
        var again = await Tool(null).RunAsync("researcher", "any more?", runId: "0a1b2c3d", arguments: Called("call-2"));

        first["status"]!.GetValue<string>().ShouldBe("completed");
        first.AsObject().ContainsKey("runId").ShouldBeFalse();
        _worker.OpenedUnder.ShouldBeNull();
        _builtFor.ShouldBe([null]);
        again["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.ConversationExpired);
    }

    [Fact]
    public async Task ARunThatRanOutOfTime_NamesItself_SoItCanBeContinued()
    {
        _worker.Hangs = true;
        var tool = new SubAgentRunTool(
            new SubAgentRegistryOptions { SubAgents = [_profile with { MaxExecutionSeconds = 0 }] },
            new FeatureConfig(SubAgentFactory: Build, RunsKeptUnder: _parent));

        var result = await tool.RunAsync("researcher", "find it", arguments: Called("call-1"));

        result["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.Timeout);
        result["runId"].ShouldNotBeNull();
    }

    // Kept as far as it got, as one out of time is.
    [Fact]
    public async Task ARunThatFailedPartWay_NamesItself_SoItCanBeContinued()
    {
        _worker.Says(new TextContent("found a.txt, and"));
        _worker.FailsWith = new InvalidOperationException("The model's host went silent.");

        var result = await Tool(_parent).RunAsync("researcher", "find it", arguments: Called("call-1"));

        result["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InternalError);
        result["message"]!.GetValue<string>().ShouldContain("went silent");
        result["hint"]!.GetValue<string>().ShouldContain("runId");
        result["runId"]!.GetValue<string>().ShouldBe(_builtFor.ShouldHaveSingleItem()!.Value.RunId);
    }

    // The model reads nothing of a turn that failed before a word, so there is no run to carry on.
    [Fact]
    public async Task ARunThatFailedBeforeAWord_NamesNone()
    {
        _worker.FailsWith = new InvalidOperationException("The model's host went silent.");

        var result = await Tool(_parent).RunAsync("researcher", "find it", arguments: Called("call-1"));

        result["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InternalError);
        result.AsObject().ContainsKey("runId").ShouldBeFalse();
    }

    private sealed class ScriptedWorker : DisposableAgent
    {
        private AIContent[] _says = [];

        public string? OpenedUnder { get; private set; }
        public List<ChatMessage> Asked { get; } = [];
        public IReadOnlyList<ChatMessage> Kept { get; set; } = [];
        public bool Hangs { get; set; }
        public Exception? FailsWith { get; set; }

        public void Says(params AIContent[] contents) => _says = contents;

        private sealed class Session : AgentSession;

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public override ValueTask DisposeThreadSessionAsync(AgentSession thread) => ValueTask.CompletedTask;

        public override Task<IReadOnlyList<ChatMessage>> GetHistoryAsync(AgentSession thread, CancellationToken ct) =>
            Task.FromResult(Kept);

        protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken ct = default) =>
            ValueTask.FromResult<AgentSession>(new Session());

        protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
            AgentSession session, JsonSerializerOptions? options = null, CancellationToken ct = default) =>
            ValueTask.FromResult(JsonSerializer.SerializeToElement(new { }));

        protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
            JsonElement serialized, JsonSerializerOptions? options = null, CancellationToken ct = default)
        {
            OpenedUnder = serialized.GetString();
            return ValueTask.FromResult<AgentSession>(new Session());
        }

        protected override async Task<AgentResponse> RunCoreAsync(
            IEnumerable<ChatMessage> messages, AgentSession? thread = null,
            AgentRunOptions? options = null, CancellationToken ct = default) =>
            (await RunCoreStreamingAsync(messages, thread, options, ct).ToListAsync(ct)).ToAgentResponse();

        protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
            IEnumerable<ChatMessage> messages, AgentSession? thread = null,
            AgentRunOptions? options = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Asked.AddRange(messages);
            if (Hangs)
            {
                await Task.Delay(Timeout.Infinite, ct);
            }

            foreach (var content in _says)
            {
                yield return new AgentResponseUpdate { Role = ChatRole.Assistant, Contents = [content] };
            }

            if (FailsWith is { } failure)
            {
                throw failure;
            }
        }
    }
}