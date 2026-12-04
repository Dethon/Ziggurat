using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.Prompts;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tests.Unit.Domain;

internal sealed class FakeAiAgent : DisposableAgent
{
    public Exception? ExceptionToThrow { get; init; }
    public Exception? RestoreExceptionToThrow { get; set; }
    public int DisposeCalls;
    public AgentResponseUpdate[] UpdatesToYield { get; init; } = [];

    public int WarmupCalls;
    public TaskCompletionSource WarmupSignaled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TimeSpan WarmupDelay { get; init; }
    public TimeSpan TurnDelay { get; init; }
    public Func<CancellationToken, Task>? TurnGate { get; init; }
    public Func<Task>? WarmupGate { get; init; }
    public ConcurrentQueue<string> Events { get; } = new();
    public ConcurrentQueue<string> RestoredSessionKeys { get; } = new();
    public ConcurrentQueue<IReadOnlyList<ChatMessage>> ReceivedMessages { get; } = new();

    public Exception? WarmupExceptionToThrow { get; init; }

    public IVirtualFileSystemRegistry? FileSystemRegistry { get; set; }

    public override IVirtualFileSystemRegistry? GetFileSystemRegistry(AgentSession thread)
        => FileSystemRegistry;

    public IReadOnlyList<PromptSkill> Skills { get; set; } = [];

    public ModelPayer PaidBy { get; set; } = ModelPayer.Deployment;

    // Whether the household no longer defines this agent as it was built.
    public bool Stale { get; set; }

    public override ValueTask<bool> IsStaleAsync(CancellationToken ct) => ValueTask.FromResult(Stale);

    public override ModelPayer Payer => PaidBy;

    // Only once warmed up, as the real agent's are: the warmup builds the session that carries the skills.
    public override IReadOnlyList<PromptSkill> GetSkills(AgentSession thread) =>
        WarmupSignaled.Task.IsCompletedSuccessfully ? Skills : [];

    public int HistoryReads;

    // What the conversation group kept of messages no run took, each keep its messages' texts.
    public ConcurrentQueue<IReadOnlyList<string>> Kept { get; } = new();

    public override Task KeepUnansweredAsync(
        AgentSession thread, IReadOnlyList<ChatMessage> messages, string? failedWith, CancellationToken ct)
    {
        Kept.Enqueue([.. messages.Select(m => m.Text)]);
        return Task.CompletedTask;
    }

    public override Task<IReadOnlyList<ChatMessage>> GetHistoryAsync(AgentSession thread, CancellationToken ct)
    {
        Interlocked.Increment(ref HistoryReads);
        return Task.FromResult<IReadOnlyList<ChatMessage>>(
            thread is FakeAgentThread fake ? [.. fake.PersistedMessages] : []);
    }

    public override async Task WarmupSessionAsync(AgentSession thread, CancellationToken ct = default)
    {
        Interlocked.Increment(ref WarmupCalls);
        if (WarmupExceptionToThrow is not null)
        {
            throw WarmupExceptionToThrow;
        }

        if (WarmupDelay > TimeSpan.Zero)
        {
            await Task.Delay(WarmupDelay, ct);
        }

        if (WarmupGate is not null)
        {
            await WarmupGate();
        }

        Events.Enqueue("warmup");
        WarmupSignaled.TrySetResult();
    }

    protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<AgentSession>(new FakeAgentThread());
    }

    protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
        AgentSession session,
        JsonSerializerOptions? jsonSerializerOptions = null,
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult(JsonSerializer.SerializeToElement(new { }));
    }

    public Func<Task>? RestoreGate { get; init; }

    protected override async ValueTask<AgentSession> DeserializeSessionCoreAsync(
        JsonElement serializedThread,
        JsonSerializerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (RestoreGate is not null)
        {
            await RestoreGate();
        }

        if (RestoreExceptionToThrow is not null)
        {
            throw RestoreExceptionToThrow;
        }

        if (serializedThread.ValueKind == JsonValueKind.String && serializedThread.GetString() is { } key)
        {
            RestoredSessionKeys.Enqueue(key);
        }
        return new FakeAgentThread();
    }

    protected override Task<AgentResponse> RunCoreAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? thread = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new AgentResponse());
    }

    protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? thread = null,
        AgentRunOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask;
        Events.Enqueue("run");
        ReceivedMessages.Enqueue(messages.ToList());
        if (ExceptionToThrow is not null)
        {
            throw ExceptionToThrow;
        }

        if (TurnGate is not null)
        {
            await TurnGate(cancellationToken);
        }

        if (TurnDelay > TimeSpan.Zero)
        {
            await Task.Delay(TurnDelay, cancellationToken);
        }

        foreach (var update in UpdatesToYield)
        {
            yield return update;
        }

        // The real agent persists the turn as part of running it, so a recall hook reading the thread
        // mid-build must not see it yet.
        if (thread is FakeAgentThread fakeThread)
        {
            fakeThread.PersistedMessages.AddRange(messages);
        }

        Events.Enqueue("run-complete");
    }

    public TaskCompletionSource DisposeSignaled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref DisposeCalls);
        DisposeSignaled.TrySetResult();
        return ValueTask.CompletedTask;
    }

    public override ValueTask DisposeThreadSessionAsync(AgentSession thread)
    {
        return ValueTask.CompletedTask;
    }

    internal sealed class FakeAgentThread : AgentSession
    {
        public List<ChatMessage> PersistedMessages { get; } = [];
    }
}