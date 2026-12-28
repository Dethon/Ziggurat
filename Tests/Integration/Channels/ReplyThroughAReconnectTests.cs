using System.Collections.Concurrent;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Security;
using Infrastructure.Clients.Channels;
using Mcp.Hosting;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Shouldly;
using Tests.Integration.McpServers;

namespace Tests.Integration.Channels;

// A health check that fails says only that the server did not answer it in time. It may be busy, with a
// reply on its way, and the conversation goes on saying things while the connection is made again. None
// of that is a reason to lose what is said, nor to wait for ever on a server that really has gone.
public sealed class ReplyThroughAReconnectTests : IAsyncLifetime
{
    private static readonly TimeSpan _checkWithin = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan _promptly = TimeSpan.FromSeconds(5);

    private readonly Asked _asked = new();
    private readonly CancellationTokenSource _stopping = new();
    private RunningServer _server = null!;
    private McpChannelConnection _connection = null!;
    private Task _run = Task.CompletedTask;

    public async Task InitializeAsync() =>
        _server = await InMemoryMcpServer.StartAsync(services => services
            .AddToolServer(new Settings())
            .AddChannelServer(DeliveryPolicy.Broadcast)
            .WithTools<ChannelTools>()
            .WithMessageFilters(filters => filters.AddIncomingFilter(next => async (context, ct) =>
            {
                if (context.JsonRpcMessage is JsonRpcRequest request)
                {
                    await _asked.OnAsync(request, ct);
                }

                await next(context, ct);
            })));

    public async Task DisposeAsync()
    {
        _asked.ReleaseAll();
        await _stopping.CancelAsync();
        await _run;
        await _connection.DisposeAsync();
        await _server.DisposeAsync();
    }

    [Fact]
    public async Task AReplyOnItsWayWhenACheckFails_IsAnswered_AndWasSentOnce()
    {
        await StartAsync(replyWithin: _promptly);
        _asked.Hold(ChannelProtocol.SendReplyTool);
        var reply = ReplyAsync("on its way");
        await Eventually.Until(() => _asked.Count(ChannelProtocol.SendReplyTool) == 1, "it reaches the channel");

        await FailACheckAsync();
        await Eventually.Until(() => _connection.IsConnected, "it is connected again");
        await Eventually.Settle();
        reply.IsCompleted.ShouldBeFalse($"{reply.Status} {reply.Exception?.InnerException}");
        _asked.Release(ChannelProtocol.SendReplyTool);

        await reply.WaitAsync(_promptly);
        _asked.Count(ChannelProtocol.SendReplyTool).ShouldBe(1);
    }

    // What starts something is still told there is no connection, as it is whenever there is none.
    [Fact]
    public async Task AReplyMadeWhileItConnectsAgain_IsSentAtOnce_AndNothingIsStartedMeanwhile()
    {
        await StartAsync(replyWithin: _promptly);
        _asked.Hold(RequestMethods.ServerDiscover);
        await FailACheckAsync();

        await ReplyAsync("meanwhile").WaitAsync(_promptly);

        _connection.IsConnected.ShouldBeFalse();
        (await CreateAsync()).ShouldBeNull();
        (await _connection.FetchAttachmentAsync("a", null, CancellationToken.None)).ShouldBeNull();
        await Should.ThrowAsync<InvalidOperationException>(
            _connection.AskApprovalAsync(ApprovalAsk.For("conv-1", [], null), CancellationToken.None));
        _asked.Release(RequestMethods.ServerDiscover);
        await Eventually.Until(() => _connection.IsConnected, "it is connected again");
        await ReplyAsync("after").WaitAsync(_promptly);
        _asked.Count(ChannelProtocol.SendReplyTool).ShouldBe(2);
    }

    // A server that is really gone holds up whoever waits on its answer, and every other channel of the
    // same reply with it. It is given so long, connected again or not, and what it was sent is never
    // sent again: it may have arrived.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReplyThatIsNeverAnswered_FailsInTime(bool connectsAgain)
    {
        await StartAsync(replyWithin: TimeSpan.FromSeconds(1));
        _asked.Hold(ChannelProtocol.SendReplyTool);
        var reply = ReplyAsync("never answered");
        await Eventually.Until(() => _asked.Count(ChannelProtocol.SendReplyTool) == 1, "it reaches the channel");
        if (!connectsAgain)
        {
            _asked.Hold(RequestMethods.ServerDiscover);
        }

        await FailACheckAsync();

        // A failure, and never a cancellation: nobody stopped anything, and that is what one says.
        (await Should.ThrowAsync<IOException>(reply.WaitAsync(_promptly))).Message.ShouldContain("unknown");
        _asked.Count(ChannelProtocol.SendReplyTool).ShouldBe(1);
        if (connectsAgain)
        {
            _asked.Release(ChannelProtocol.SendReplyTool);
            await ReplyAsync("after").WaitAsync(_promptly);
        }
        else
        {
            await Should.ThrowAsync<InvalidOperationException>(ReplyAsync("after"));
        }
    }

    [Fact]
    public async Task TheEndOfTheRun_EndsAReplyOnItsWayThroughAnOldConnection()
    {
        await StartAsync(replyWithin: TimeSpan.FromMinutes(1));
        _asked.Hold(ChannelProtocol.SendReplyTool);
        var reply = ReplyAsync("on its way");
        await Eventually.Until(() => _asked.Count(ChannelProtocol.SendReplyTool) == 1, "it reaches the channel");
        await FailACheckAsync();
        await Eventually.Until(() => _connection.IsConnected, "it is connected again");

        await _stopping.CancelAsync();

        await _run.WaitAsync(_promptly);
        // A failure, and never a cancellation: nobody stopped anything, and that is what one says.
        (await Should.ThrowAsync<IOException>(reply.WaitAsync(_promptly))).Message.ShouldContain("unknown");
        await Should.ThrowAsync<InvalidOperationException>(ReplyAsync("after"));
    }

    private async Task StartAsync(TimeSpan replyWithin)
    {
        _connection = new McpChannelConnection(
            "test", healthCheckInterval: TimeSpan.FromMilliseconds(100), mcpSecret: McpTestSecret.Value,
            callTokens: McpTestSecret.CallTokens, healthCheckTimeout: _checkWithin, replyWithin: replyWithin);
        _run = _connection.RunAsync(_server.Endpoint, () => [], _stopping.Token);
        await Eventually.Until(() => _connection.IsConnected, "it is connected");

        // Its registration asks for the list as well, so a check is the one after.
        await Eventually.Until(() => _asked.Count(RequestMethods.ToolsList) >= 2, "it is being checked");
    }

    // One check is not answered, and the connection is made again.
    private async Task FailACheckAsync()
    {
        var connects = _asked.Count(RequestMethods.ServerDiscover);
        _asked.Hold(RequestMethods.ToolsList);
        await Eventually.Until(() => _asked.Count(RequestMethods.ServerDiscover) > connects, "it begins to connect again");
        _asked.Release(RequestMethods.ToolsList);
    }

    private Task<ReplyReceipt> ReplyAsync(string content) => _connection.SendReplyAsync(
        new SendReplyParams
        {
            ConversationId = "conv-1", Content = content, ContentType = ReplyContentType.Text, IsComplete = false
        },
        CancellationToken.None);

    private Task<string?> CreateAsync() => _connection.CreateConversationAsync(
        "jonas", "A topic", "fran", "hello", address: null, existingConversationId: null, principal: null, group: false, turnKey: null,
        CancellationToken.None);

    private sealed record Settings : IMcpHostSettings
    {
        public McpGateSettings Mcp => McpTestSecret.Gate;
    }

    // What the server was asked, a tool by its name, and what it does not answer until it is let.
    private sealed class Asked
    {
        private readonly ConcurrentQueue<string> _all = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _held = new();

        public int Count(string what) => _all.Count(asked => asked == what);

        public void Hold(string what) =>
            _held[what] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release(string what)
        {
            if (_held.TryRemove(what, out var held))
            {
                held.TrySetResult();
            }
        }

        public void ReleaseAll() => _held.Keys.ToList().ForEach(Release);

        public async Task OnAsync(JsonRpcRequest request, CancellationToken ct)
        {
            var what = request.Method == RequestMethods.ToolsCall
                ? request.Params!["name"]!.GetValue<string>()
                : request.Method;
            _all.Enqueue(what);
            if (_held.TryGetValue(what, out var held))
            {
                await held.Task.WaitAsync(ct);
            }
        }
    }

    [McpServerToolType]
    private sealed class ChannelTools
    {
        [McpServerTool(Name = ChannelProtocol.SendReplyTool)]
        public static string Reply(string conversationId, string content) => "ok";

        [McpServerTool(Name = ChannelProtocol.CreateConversationTool)]
        public static string Create(string agentId) => "conv-1";

        [McpServerTool(Name = ChannelProtocol.RequestApprovalTool)]
        public static string Approve(string conversationId) => "approved";

        [McpServerTool(Name = ChannelProtocol.FetchAttachmentTool)]
        public static string Fetch(string attachmentId) => "AAAA";
    }
}