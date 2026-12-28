using Microsoft.AspNetCore.Components;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.Services;

namespace Tests.Unit.WebChat.Client.Services;

public sealed class ChannelEndpointResolverTests
{
    private readonly FakeConfigService _config = new() { Config = new AppConfig("http://channel:5010/") };

    // Behind the proxy the answer is the page's own origin whatever the host is configured with, and asking the
    // host first put a round trip in front of every opening of the app.
    [Fact]
    public async Task BehindTheProxy_ItIsThePagesOwnOrigin_AndTheHostIsNotAsked()
    {
        var resolver = new ChannelEndpointResolver(_config, new PageAt("https://chat.example.com/"));

        (await resolver.ResolveAsync("/hubs/chat")).ShouldBe("https://chat.example.com/hubs/chat");
        _config.ConfigCalls.ShouldBe(0);
    }

    [Theory]
    [InlineData("http://channel:5010/", "http://channel:5010/hubs/chat")]
    [InlineData(null, "http://localhost/hubs/chat")]
    public async Task WithNoProxyInFront_ItIsWhereTheHostSays(string? agentUrl, string expected)
    {
        _config.Config = new AppConfig(agentUrl);
        var resolver = new ChannelEndpointResolver(_config, new PageAt("http://localhost/"));

        (await resolver.ResolveAsync("hubs/chat")).ShouldBe(expected);
    }

    private sealed class PageAt : NavigationManager
    {
        public PageAt(string baseUri) => Initialize(baseUri, baseUri);
    }
}