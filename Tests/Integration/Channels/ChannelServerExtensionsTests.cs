using System.Text.Json.Nodes;
using Domain.Security;
using Domain.Tools;
using Mcp.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Protocol;
using Shouldly;
using Tests.Integration.McpServers;

namespace Tests.Integration.Channels;

// The registration seam. One call wires the inbox, the transport tool, the error filter and the
// emitter, so a new transport supplies only its reply-sending logic. These assertions are about
// the shared call itself; each real server's use of it is pinned by ChannelReceiveContractTests.
public class ChannelServerExtensionsTests
{
    // A server takes Infrastructure only when it needs one of its adapters, and says why. A
    // reference from here would make that choice for every server at once, handing each a browser
    // automation library, a cache client, a printing library, a console UI toolkit and the whole
    // agent stack as transitive dependencies, and nothing else in the build would object.
    [Fact]
    public void McpHosting_ReferencesNothingFromInfrastructure() =>
        typeof(ChannelServerExtensions).Assembly
            .GetReferencedAssemblies()
            .Select(reference => reference.Name)
            .ShouldNotContain("Infrastructure");

    [Fact]
    public void AddChannelServer_BufferAlwaysWithoutASubscriberId_ThrowsAtRegistration() =>
        Should.Throw<ArgumentException>(() =>
            new ServiceCollection().AddMcpServer().AddChannelServer(DeliveryPolicy.BufferAlways));

    [Fact]
    public void AddChannelServer_BroadcastWithASubscriberId_ThrowsAtRegistration() =>
        Should.Throw<ArgumentException>(() =>
            new ServiceCollection().AddMcpServer().AddChannelServer(DeliveryPolicy.Broadcast, "channel-x"));

    private sealed record ProbeSettings(string Name) : IMcpHostSettings
    {
        public McpGateSettings Mcp => McpTestSecret.Gate;
    }

    // A channel server has one inbox and one delivery policy. The call-tool filter already guards
    // itself, so a second call used to leave the filter alone and silently swap the emitter — last
    // policy wins, and a server that meant Broadcast would start gating on live subscribers. Today
    // it only fails incidentally, on the duplicate channel_receive tool name, which says nothing
    // about the policy that was lost.
    [Fact]
    public void AddChannelServer_CalledTwice_FailsInsteadOfSwappingThePolicy()
    {
        var builder = new ServiceCollection().AddMcpHost(new ProbeSettings("probe"));
        builder.AddChannelServer(DeliveryPolicy.Broadcast);

        Should.Throw<InvalidOperationException>(
                () => builder.AddChannelServer(DeliveryPolicy.GateOnLive))
            .Message.ShouldContain("AddChannelServer");
    }

    // An HttpClient timeout throws TaskCanceledException with the same shape as a genuine
    // cancellation, but the request's own token was never cancelled — this must not escape the
    // filter the way a real caller cancellation does.
    [Fact]
    public async Task CallToolFilter_ATaskCanceledExceptionWithNoCallerCancellation_BecomesTheFiltersErrorResult()
    {
        await using var server = await StartAsync(Marked);

        var timedOut = await server.Client.CallToolAsync("times_out");

        InMemoryMcpServer.Text(timedOut).ShouldContain(Marker);
    }

    // Only a genuine caller cancellation — the request's own token tripping — is exempt from the
    // filter's error mapping. Proven server-side: the mapper must never run once the caller who
    // issued the request is gone, regardless of what the client observes about a dead connection.
    [Fact]
    public async Task CallToolFilter_ACancelledRequestToken_NeverReachesTheErrorMapper()
    {
        var mapped = false;
        var server = await StartAsync(ex =>
        {
            mapped = true;
            return Marked(ex);
        });

        var hangingCall = server.Client.CallToolAsync("hangs").AsTask();
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        await server.Client.DisposeAsync();

        await Should.ThrowAsync<Exception>(() => hangingCall);
        await Eventually.Settle();
        mapped.ShouldBeFalse();

        await server.App.StopAsync();
        await server.App.DisposeAsync();
    }

    private const string Marker = "mapped-by-the-channel-filter";

    private static CallToolResult Marked(Exception ex) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = $"{Marker}: {ex.Message}" }]
    };

    // A channel server passes no error result, and used to answer a bare exception message: no
    // code, no retryability, nothing about what to do next. It answers the same envelope every
    // tool server does, so a failure reads the same wherever a model meets it.
    [Fact]
    public async Task CallToolFilter_AnyOtherException_BecomesTheStandardErrorEnvelope()
    {
        await using var server = await StartAsync();

        var result = await server.Client.CallToolAsync("throws");

        result.IsError.ShouldBe(true);
        var envelope = JsonNode.Parse(result.Content.OfType<TextContentBlock>().First().Text)!.AsObject();
        envelope["ok"]!.GetValue<bool>().ShouldBeFalse();
        envelope["message"]!.GetValue<string>().ShouldContain("boom");
        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InternalError);
        envelope["retryable"]!.GetValue<bool>().ShouldBe(ToolError.IsRetryable(ToolError.Codes.InternalError));
    }

    private static Task<RunningServer> StartAsync(Func<Exception, CallToolResult>? errorResult = null) =>
        InMemoryMcpServer.StartAsync(services => services
            .AddMcpServer()
            .WithHttpTransport()
            .WithTools<FailingTools>()
            .AddChannelServer(DeliveryPolicy.Broadcast, errorResult: errorResult));
}