using Domain.Agents;
using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Infrastructure.Agents;
using Infrastructure.Tunnels;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Agents;

// The agent's sweep against the apps server, which keeps every household's conversations' working copies: a deleted
// conversation's goes, what it had not published kept as a commit, each judged by its own household's word.
public sealed class KeptWorkingCopiesSweepTests : IAsyncLifetime
{
    private AppsServer _server = null!;
    private readonly Mock<IThreadStateStore> _store = new();
    private readonly Dictionary<string, IReadOnlyList<ConversationRef>?> _named = new()
    {
        [AppsServer.Her.TenantId] = [], [AppsServer.Neighbour.TenantId] = []
    };

    public async Task InitializeAsync()
    {
        _server = await AppsServer.StartAsync();
        foreach (var person in new[] { AppsServer.Her, AppsServer.Neighbour })
        {
            var making = _server.Conversation(person, "making");
            await making.WriteAsync("/glucose/app.json", AppsServer.Manifest());
            await making.WriteAsync("/glucose/index.html", "<h1>One</h1>");
            await making.RunAsync("glucose", "./publish");
        }
    }

    public async Task DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public async Task ADeletedConversationsCopy_IsRemoved_ItsUnpublishedWorkKept_AndALivingOnesIsNot()
    {
        var (alive, deleted) = (_server.Conversation(AppsServer.Her, "alive"), _server.Conversation(AppsServer.Her, "deleted"));
        await alive.WriteAsync("/glucose/alive.js", "alive");
        await deleted.WriteAsync("/glucose/draft.js", "draft");
        Knows(alive);

        var removed = await Sweeper().SweepAsync(CancellationToken.None);

        removed.ShouldBe(1);
        (await alive.ReadAsync("/glucose/alive.js")).ShouldBe("alive");
        (await deleted.ReadAsync("/glucose/draft.js")).ShouldBeNull();
        var kept = (await alive.RunAsync("glucose", "./history")).Split('\n').Single(line => line.Contains("never published"));
        kept.ShouldContain("deleted");
        await alive.RunAsync("glucose", $"./restore {kept.Trim().Split(' ')[0]}");
        (await alive.ReadAsync("/glucose/draft.js")).ShouldBe("draft");
    }

    // The usual case: nobody else has work of their own there, and its loss is nobody's.
    [Fact]
    public async Task TheOnlyCopyThereIs_IsRemovedOnceItsConversationIsGone()
    {
        await _server.Conversation(AppsServer.Her, "deleted").WriteAsync("/glucose/draft.js", "draft");

        (await Sweeper().SweepAsync(CancellationToken.None)).ShouldBe(1);
        (await Sweeper().SweepAsync(CancellationToken.None)).ShouldBe(0);
    }

    // A household whose schedules cannot be asked keeps its own copies, and holds up nobody else's.
    [Fact]
    public async Task EachHouseholdsCopies_AreJudgedByItsOwnSchedules()
    {
        var (hers, theirs) = (_server.Conversation(AppsServer.Her, "hers"), _server.Conversation(AppsServer.Neighbour, "theirs"));
        await hers.WriteAsync("/glucose/draft.js", "hers");
        await theirs.WriteAsync("/glucose/draft.js", "theirs");
        _named[AppsServer.Her.TenantId] = null;

        (await Sweeper().SweepAsync(CancellationToken.None)).ShouldBe(1);

        (await hers.ReadAsync("/glucose/draft.js")).ShouldBe("hers");
        (await theirs.ReadAsync("/glucose/draft.js")).ShouldBeNull();
        _named[AppsServer.Her.TenantId] = [new ConversationRef("jonas", "hers")];
        (await Sweeper().SweepAsync(CancellationToken.None)).ShouldBe(0);
    }

    // Nor does a household whose agents cannot be read, one that was removed say.
    [Fact]
    public async Task AHouseholdThatCannotBeRead_HoldsUpNoOther()
    {
        await _server.Conversation(AppsServer.Her, "hers").WriteAsync("/glucose/draft.js", "hers");
        await _server.Conversation(AppsServer.Neighbour, "theirs").WriteAsync("/glucose/draft.js", "theirs");

        (await Sweeper(unread: AppsServer.Her.TenantId).SweepAsync(CancellationToken.None)).ShouldBe(1);
    }

    private void Knows(AppsConversation conversation) =>
        _store.Setup(s => s.IsKnownAsync(
                new AgentKey(conversation.Turn.ConversationId, conversation.Turn.AgentId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

    private KeptConversationSweeper Sweeper(string? unread = null) =>
        new(
            () => KeptServers.OfEveryHousehold(new SharedServers { Apps = _server.Endpoint }, McpTestSecret.Credentials, McpTestSecret.CallTokens),
            new KeptConversationSweep(_store.Object, _ => false, NullLogger.Instance),
            (_, household, _) => household == unread
                ? throw new InvalidOperationException("no such household")
                : Task.FromResult<IReadOnlySet<string>>(new HashSet<string> { "jonas" }),
            (household, _) => Task.FromResult(_named[household]),
            TimeProvider.System,
            NullLogger<KeptConversationSweeper>.Instance);
}