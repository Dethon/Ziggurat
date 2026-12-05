using System.Collections.Concurrent;
using Domain.Agents;
using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Infrastructure.Agents;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using Moq;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Agents;

// The agent's sweep against a sandbox server over the wire: what the server keeps of a conversation
// that is gone is removed, and nothing else is.
public class KeptConversationSweeperTests(McpSandboxServerFixture fixture) : IClassFixture<McpSandboxServerFixture>
{
    private const string Household = "t-home";

    private readonly ConversationContext _alive = TestTurns.Of($"7:{Random.Shared.Next()}");
    private readonly ConversationContext _deleted = TestTurns.Of($"7:{Random.Shared.Next()}");
    private readonly Mock<IThreadStateStore> _store = new();
    private readonly ConcurrentDictionary<ConversationRef, byte> _running = new();

    private KeptConversationSweeper Sweeper(IReadOnlyList<ConversationRef>? named, Action<ConversationRef>? asked = null) =>
        new(
            () => [new KeptServer(Household, "sandbox", ct => McpClient.CreateAsync(McpTestSecret.Transport(fixture.McpEndpoint), cancellationToken: ct))],
            new KeptConversationSweep(
                _store.Object,
                conversation =>
                {
                    var running = _running.ContainsKey(conversation);
                    asked?.Invoke(conversation);
                    return running;
                },
                NullLogger.Instance),
            (_, _) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string> { "jonas" }),
            (_, _) => Task.FromResult(named),
            TimeProvider.System,
            NullLogger<KeptConversationSweeper>.Instance);

    private async Task<string> WorkspaceOfAsync(ConversationContext conversation)
    {
        await using var client = await McpClient.CreateAsync(McpTestSecret.Transport(fixture.McpEndpoint, conversation: conversation));
        await client.CallToolAsync("fs_exec", new Dictionary<string, object?> { ["path"] = (fixture.HomeDir + "-workspace").TrimStart('/'), ["command"] = "echo kept > note.md" });
        var workspace = Path.Combine(fixture.WorkspacesDir, ConversationKey.TryOf(conversation)!.Segment);
        File.Exists(Path.Combine(workspace, "note.md")).ShouldBeTrue();
        return workspace;
    }

    private void Knows(ConversationContext conversation) =>
        _store.Setup(s => s.IsKnownAsync(new AgentKey(conversation.ConversationId, conversation.AgentId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

    [SkippableFact]
    public async Task WhatTheSandboxKeepsOfAConversationThatIsGone_IsRemoved_AndALivingOnesIsNot()
    {
        var alive = await WorkspaceOfAsync(_alive);
        var deleted = await WorkspaceOfAsync(_deleted);
        Knows(_alive);

        var removed = await Sweeper(named: []).SweepAsync(CancellationToken.None);

        removed.ShouldBeGreaterThanOrEqualTo(1);
        Directory.Exists(deleted).ShouldBeFalse();
        File.Exists(Path.Combine(alive, "note.md")).ShouldBeTrue();
    }

    // The deletion's notice and the stop that goes with it take different ways through the agent:
    // the look the notice starts can find the conversation's group still ending. It is looked at
    // again when that group has ended, not six hours later.
    [SkippableFact]
    public async Task AConversationDeletedMidTurn_IsSweptOnceItsGroupHasEnded()
    {
        var deleted = await WorkspaceOfAsync(_deleted);
        await WorkspaceOfAsync(_alive);
        Knows(_alive);
        var stillRunning = new ConversationRef(_deleted.AgentId, _deleted.ConversationId);
        _running[stillRunning] = 0;
        // Released once the notice's look has read the conversation as running: that look keeps it.
        var foundRunning = new SemaphoreSlim(0);
        var sweeper = Sweeper(named: [], asked: conversation =>
        {
            if (conversation == stillRunning)
            {
                foundRunning.Release();
            }
        });
        await sweeper.StartAsync(CancellationToken.None);

        sweeper.SaidGone(_deleted.ConversationId);
        (await foundRunning.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBeTrue();
        _running.Clear();
        sweeper.Ended(new AgentKey(_deleted.ConversationId, _deleted.AgentId));

        await Eventually.Until(() => !Directory.Exists(deleted), "the deleted conversation's workspace goes once its group has ended");
        await sweeper.StopAsync(CancellationToken.None);
    }

    [SkippableFact]
    public async Task AWorkspaceAScheduleStillNames_Stays_AndSoDoesEverythingWhileTheSchedulesCannotBeAsked()
    {
        var deleted = await WorkspaceOfAsync(_deleted);
        await WorkspaceOfAsync(_alive);
        Knows(_alive);
        var other = Directory.EnumerateDirectories(fixture.WorkspacesDir)
            .Select(d => ConversationKey.TryRead(Path.GetFileName(d))!.Conversation).ToList();

        await Sweeper(named: null).SweepAsync(CancellationToken.None);
        var unasked = Directory.Exists(deleted);
        await Sweeper(named: other).SweepAsync(CancellationToken.None);

        unasked.ShouldBeTrue();
        Directory.Exists(deleted).ShouldBeTrue();
    }
}