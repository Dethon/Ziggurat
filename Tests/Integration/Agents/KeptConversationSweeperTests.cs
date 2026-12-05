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

    private KeptConversationSweeper Sweeper(IReadOnlyList<ConversationRef>? named) =>
        new(
            () => [new KeptServer(Household, "sandbox", ct => McpClient.CreateAsync(McpTestSecret.Transport(fixture.McpEndpoint), cancellationToken: ct))],
            new KeptConversationSweep(_store.Object, _ => false, NullLogger.Instance),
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