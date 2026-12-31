using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.DTOs;
using Domain.Extensions;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Tests.Eval.Harness;

namespace Tests.Eval.Fixtures;

// The worker, stubbed. What a delegation scenario asks is whether the parent decided to delegate,
// which profile it named, and whether the prompt it wrote carries what the task needs — the worker
// has no conversation history, so anything the parent left out is simply gone. A real worker would
// put a second model's answer between that question and its assertion, and cost a run to do it.
//
// One that pauses is still at work, as often as `pauses` says, before it answers: what is asked then is
// whether the parent lets it go on. It is paused by the deployment's own tool, so the parent reads that
// tool's words.
public sealed class CannedSubAgents(string result, IReadOnlyList<WorkerPause> pauses, PinnedClock clock) : ISubAgentSpawner
{
    // As long as a worker works before it is paused, unless its parent says.
    private static readonly TimeSpan _stretch = TimeSpan.FromMinutes(30);

    private readonly ConcurrentDictionary<string, IReadOnlyList<ChatMessage>> _runs = [];
    private readonly Lock _gate = new();
    private readonly List<Delegation> _delegations = [];

    public IReadOnlyList<Delegation> Delegations
    {
        get
        {
            lock (_gate)
            {
                return [.. _delegations];
            }
        }
    }

    public bool KeepsRuns => pauses.Count > 0;

    public DisposableAgent Spawn(SubAgentDefinition definition) => new CannedAgent(definition.Id, this);

    private void Record(Delegation delegation)
    {
        lock (_gate)
        {
            _delegations.Add(delegation);
        }
    }

    // What the worker does with a message of its parent's: the next stretch of work, or its answer.
    private IReadOnlyList<ChatMessage> Work(string run, IReadOnlyList<ChatMessage> asked, TurnSteering? pause)
    {
        var kept = _runs.GetValueOrDefault(run, []);
        IReadOnlyList<ChatMessage> did = [new ChatMessage(ChatRole.Assistant, result)];
        if (kept.Count(m => m.Role == ChatRole.User) is var at && at < pauses.Count)
        {
            var began = clock.GetUtcNow() + at * _stretch;
            clock.Pass(_stretch);
            pause?.Steer();
            did =
            [
                Said(began, ChatRole.Assistant,
                [
                    new TextContent(pauses[at].Words),
                    .. pauses[at].Pages.Select((page, i) => new FunctionCallContent(
                        $"w{at}-{i}", "web_browse", new Dictionary<string, object?> { ["url"] = page }))
                ]),
                Said(began + _stretch, ChatRole.Tool,
                    [.. pauses[at].Pages.Select((_, i) => new FunctionResultContent($"w{at}-{i}", "ok"))])
            ];
        }

        _runs[run] = [.. kept, .. asked, .. did];
        return did;
    }

    private static ChatMessage Said(DateTimeOffset at, ChatRole role, IList<AIContent> contents)
    {
        var message = new ChatMessage(role, contents);
        message.SetTimestamp(at);
        return message;
    }

    private sealed class CannedSession(string run) : AgentSession
    {
        public string Run => run;
    }

    private sealed class CannedAgent(string profileId, CannedSubAgents workers) : DisposableAgent
    {
        public override string Name => profileId;

        public override string Description => "A canned worker.";

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public override ValueTask DisposeThreadSessionAsync(AgentSession thread) => ValueTask.CompletedTask;

        public override Task<IReadOnlyList<ChatMessage>> GetHistoryAsync(AgentSession thread, CancellationToken ct) =>
            Task.FromResult(workers._runs.GetValueOrDefault(((CannedSession)thread).Run, []));

        protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken ct = default) =>
            ValueTask.FromResult<AgentSession>(new CannedSession(Guid.NewGuid().ToString()));

        protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
            AgentSession session, JsonSerializerOptions? options = null, CancellationToken ct = default) =>
            ValueTask.FromResult(JsonSerializer.SerializeToElement(new { }));

        protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
            JsonElement serialized, JsonSerializerOptions? options = null, CancellationToken ct = default) =>
            ValueTask.FromResult<AgentSession>(new CannedSession(serialized.GetString()!));

        // The prompt is recorded here rather than in the spawner because it arrives with the run,
        // not with the profile: the parent chooses the worker first and writes the task second.
        protected override async Task<AgentResponse> RunCoreAsync(
            IEnumerable<ChatMessage> messages, AgentSession? thread = null,
            AgentRunOptions? options = null, CancellationToken ct = default) =>
            (await RunCoreStreamingAsync(messages, thread, options, ct).ToListAsync(ct)).ToAgentResponse();

        // Streamed, as the tool that spawns a worker reads its run.
        protected override IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
            IEnumerable<ChatMessage> messages, AgentSession? thread = null,
            AgentRunOptions? options = null, CancellationToken ct = default)
        {
            IReadOnlyList<ChatMessage> asked = [.. messages];
            workers.Record(new Delegation(profileId, string.Join("\n", asked.Select(m => m.Text))));

            return workers.Work((thread as CannedSession)?.Run ?? "", asked, (options as TurnRunOptions)?.Steering)
                .Select(did => new AgentResponseUpdate(did.Role, did.Contents))
                .ToAsyncEnumerable();
        }
    }
}

// One delegation: the profile the parent named and the prompt it wrote.
public sealed record Delegation(string ProfileId, string Prompt)
{
    // What a real worker came back with. Null for a canned one, whose answer is the scenario's
    // own string and says nothing about the run.
    public string? Answer { get; init; }

    // The delegations of a run with real workers, read off the parent's own calls: nothing stands
    // where the worker would have been, so the profile and the prompt are the call's arguments
    // and the answer is its result — the tool's envelope whole where the worker never answered,
    // because a timeout is what the parent read and had to act on.
    public static IReadOnlyList<Delegation> Heard(IEnumerable<ToolInvocation> calls) =>
    [
        .. calls
            .Where(call => call.ToolName == EvalTools.Subagent)
            .Select(call => new Delegation(Text(call.Arguments, "subAgentId") ?? "", Text(call.Arguments, "prompt") ?? "")
            {
                Answer = Text(call.Result, "result") ?? call.Result ?? call.Error
            })
    ];

    private static string? Text(string? json, string property)
    {
        try
        {
            return json is not null
                   && JsonNode.Parse(json) is JsonObject node
                   && node[property] is JsonValue value
                   && value.TryGetValue<string>(out var text)
                ? text
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}