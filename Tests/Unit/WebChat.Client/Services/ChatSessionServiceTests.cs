using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Contracts;
using WebChat.Client.Models;

namespace Tests.Unit.WebChat.Client.Services;

public sealed class ChatSessionServiceTests
{
    private static readonly StoredTopic _topic = StoredTopic.FromMetadata(TestChat.Topic("topic-1"));

    // Of each: a side chat and the chat it was opened beside are worked in at once.
    [Fact]
    public async Task EnsureCurrent_AsksTheHubOnceOfEachConversation()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        var sessions = client.Service<IChatSessionService>();

        (await sessions.EnsureCurrentAsync(_topic)).ShouldBe(SessionStart.Started);
        (await sessions.EnsureCurrentAsync(StoredTopic.FromMetadata(TestChat.Topic("topic-1")))).ShouldBe(SessionStart.Started);
        Started(transport).ShouldBe(["topic-1"]);

        await sessions.EnsureCurrentAsync(StoredTopic.FromMetadata(TestChat.Topic("topic-2")));
        await sessions.EnsureCurrentAsync(_topic);
        Started(transport).ShouldBe(["topic-1", "topic-2"]);
    }

    [Fact]
    public async Task EnsureCurrent_OfAConversationOpened_AsksNothingMore()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        var sessions = client.Service<IChatSessionService>();

        await sessions.StartSessionAsync(_topic);

        (await sessions.EnsureCurrentAsync(_topic)).ShouldBe(SessionStart.Started);
        Started(transport).ShouldBe(["topic-1"]);
    }

    [Fact]
    public async Task EnsureCurrent_OnceTheSessionIsCleared_StartsItAgain()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        var sessions = client.Service<IChatSessionService>();
        await sessions.StartSessionAsync(_topic);

        sessions.ClearSessions();
        await sessions.EnsureCurrentAsync(_topic);

        Started(transport).ShouldBe(["topic-1", "topic-1"]);
    }

    // The hub holds its sessions in memory, so one that restarted under the page has none of them.
    [Fact]
    public async Task EnsureCurrent_OnAnotherConnection_StartsItAgain()
    {
        await using var client = new ScriptedChatClient();
        await client.ConnectAsync();
        var sessions = client.Service<IChatSessionService>();
        await sessions.StartSessionAsync(_topic);

        await client.LiveConnection.RenewAsync();
        await sessions.EnsureCurrentAsync(_topic);
        await sessions.EnsureCurrentAsync(_topic);

        Started(client.Transport).ShouldBe(["topic-1"]);
    }

    // Neither makes the session current, so the next to act in the conversation asks again.
    [Fact]
    public async Task EnsureCurrent_RefusedAndNotLive_AreToldApart_AndAreAskedAgain()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        var sessions = client.Service<IChatSessionService>();

        transport.Answer("StartSession", false);
        (await sessions.EnsureCurrentAsync(_topic)).ShouldBe(SessionStart.Refused);

        client.GoNotLive();
        (await sessions.EnsureCurrentAsync(_topic)).ShouldBe(SessionStart.NotLive);

        client.GoLive();
        transport.Answer("StartSession", true);
        (await sessions.EnsureCurrentAsync(_topic)).ShouldBe(SessionStart.Started);
    }

    private static IEnumerable<object?> Started(FakeHubConnection transport) =>
        transport.Calls.Where(c => c.MethodName == "StartSession").Select(c => c.Arguments[1]);
}