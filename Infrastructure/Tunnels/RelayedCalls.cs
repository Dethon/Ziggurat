using Domain.Contracts;
using Domain.DTOs.Metrics;
using Domain.DTOs.Tunnel;
using Domain.DTOs.Voice;
using Domain.Security;
using Infrastructure.Agents;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Tunnels;

// A shared deployment server's request to a household's own server, forwarded down that server's
// tunnel: the relay's endpoint is the only way a shared server reaches one, since a household's
// server has no address on the deployment's network.
//
// The caller is checked against what the agent already holds: it names itself (CallerHeader) and
// presents the credential its own /mcp asks for, which is the agent's credential for dialling it
// (McpCredentials, MCP__SECRETS__<name>) — so no secret exists for this endpoint, and holding one
// server's credential opens only what that server may reach. What it may reach is the list below,
// by household server and by path under it; anything else is refused before a byte is forwarded.
//
// The request goes on without the caller's credential, its name, the household it named or the
// deployment's announce secret, presenting the household's server the credential of its own tunnel
// instead (the mcp tag's pool, RelayHandler), so nothing of the deployment's reaches a household.
//
// Which household: the one the request names (HouseholdHeader), and that household's server of the
// name alone — another household's of the same name is never reached instead. A caller on the list
// is a shared server, which serves every household and so may act for any of them; it names the
// household each request is for from what it holds, the timers server from the verified call that
// armed the timer, Sugary from the person whose glucose it watches. A request naming none is refused: there is no household it could be for.
public sealed class RelayedCalls(
    TunnelForwarder forwarder,
    McpCredentials credentials,
    IMetricsPublisher metrics,
    ILogger<RelayedCalls> logger)
{
    public const string RefusedErrorType = "RelayedCallRefused";

    // The timers server rings, dismisses and validates satellites on the household's voice server, its
    // announce API beside /mcp on the same listener; Sugary rings a glucose alarm there the same way.
    // The chat hub and Telegram have a household's recordings read and its replies said there, by
    // the household's own whisper and Kokoro, and reach nothing else of it.
    private static readonly IReadOnlyList<Reach> _reaches =
    [
        new("mcp-timers", HouseholdServerNames.Voice, "/api/voice"),
        new("mcp-sugary", HouseholdServerNames.Voice, "/api/voice"),
        new("mcp-channel-signalr", HouseholdServerNames.Voice, HouseholdSpeechProtocol.Path),
        new("mcp-channel-telegram", HouseholdServerNames.Voice, HouseholdSpeechProtocol.Path)
    ];

    // What the caller sent for the relay alone, and the deployment's own secret for the voice API,
    // which a household's server is never told.
    private static readonly string[] _withheld =
        [RelayedCallProtocol.CallerHeader, RelayedCallProtocol.HouseholdHeader, "X-Announce-Token"];

    public async Task ForwardAsync(HttpContext context, string server)
    {
        var caller = context.Request.Headers[RelayedCallProtocol.CallerHeader].ToString();
        // The path as Kestrel normalised it, never the route's raw value, so a dot segment cannot walk
        // out of what the caller may reach.
        context.Request.Path.StartsWithSegments(RelayedCallProtocol.For(server), out var rest);
        if (!Presents(context.Request, caller))
        {
            await RefuseAsync(context, StatusCodes.Status401Unauthorized, caller, server,
                "the caller did not present its own credential");
            return;
        }

        if (!_reaches.Any(r => r.Caller == caller && r.Server == server && rest.StartsWithSegments(r.Under)))
        {
            await RefuseAsync(context, StatusCodes.Status403Forbidden, caller, server,
                $"{caller} may not reach {server}{rest}");
            return;
        }

        var household = context.Request.Headers[RelayedCallProtocol.HouseholdHeader].ToString();
        if (household.Length == 0)
        {
            await RefuseAsync(context, StatusCodes.Status403Forbidden, caller, server,
                $"{caller} named no household, and {server} is always one household's");
            return;
        }

        await forwarder.ForwardAsync(context, household, server, TunnelProtocol.McpTag, rest, _withheld, TunnelForwarder.UnreachableAsync);
    }

    private bool Presents(HttpRequest request, string caller) =>
        caller.Length > 0
        && credentials.For(ServerAddress.Named(caller)) is { } credential
        && SharedSecret.Matches(request.Headers.Authorization.ToString(), credential);

    private async Task RefuseAsync(HttpContext context, int status, string caller, string server, string reason)
    {
        logger.LogWarning("Refused a relayed call to {Server} claiming to be {Caller}: {Reason}", server, caller, reason);
        metrics.Publish(new ErrorEvent
        {
            Service = "agent",
            ErrorType = RefusedErrorType,
            Message = $"A relayed call to household server '{server}' claiming '{caller}' was refused: {reason}"
        });
        context.Response.StatusCode = status;
        await context.Response.WriteAsync(reason, context.RequestAborted);
    }

    private sealed record Reach(string Caller, string Server, PathString Under);
}