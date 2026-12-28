using Microsoft.AspNetCore.Components;
using WebChat.Client.Contracts;

namespace WebChat.Client.Services;

// Where the channel server is: the hub, the upload store, dictation and voice mode, none of them on the
// host that served this page. Behind the reverse proxy (HTTPS) it is the page's own origin, which the proxy
// routes, and the host is not asked: that was a round trip in front of the first connection. Otherwise it is
// the configured agent URL.
public sealed class ChannelEndpointResolver(
    IConfigService configService,
    NavigationManager navigationManager)
{
    public async Task<string> ResolveAsync(string serverRelativePath)
    {
        var path = "/" + serverRelativePath.TrimStart('/');
        var agentUrl = navigationManager.BaseUri.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? null
            : (await configService.GetConfigAsync()).AgentUrl;

        return string.IsNullOrEmpty(agentUrl)
            ? navigationManager.ToAbsoluteUri(path).ToString()
            : $"{agentUrl.TrimEnd('/')}{path}";
    }
}