using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.DTOs.Tunnel;
using Domain.Metrics;
using Domain.Monitor;
using Domain.Security;
using Domain.Security.Signing;

namespace Agent.App;

// Who a voice server's call on one of the agent's internal routes is for: whoever the accounts service's
// assertion for a voice turn names — the person, or the household's guest — checked as a turn's is, and
// never anything the body says. No secret guards these routes, and none is needed for what they decide: a
// caller can ask only for someone the service vouched for to it.
public static class VoiceCaller
{
    // The same feed entry a turn refused for its assertion makes: the same check failed.
    public const string RefusedErrorType = ChatMonitor.AssertionRefusedErrorType;

    // `asked` is what was asked for, as the refusal says it. Exactly one of the two is null.
    public static async Task<(IdentityClaims? Identity, IResult? Refusal)> AdmitAsync(
        HttpContext http, string asked, AssertionVerifier assertions, IMetricsPublisher metrics, ILogger logger)
    {
        var admission = await assertions.VerifyTurnAsync(
            AssertionVerifier.AssertionOf(http.Request.Headers), ChannelIds.Voice, http.RequestAborted);
        if (admission is TurnAdmission.Refused(var reason))
        {
            logger.LogWarning("Refused a voice {Asked}: its assertion is {Reason}", asked, reason);
            metrics.Publish(new ErrorEvent
            {
                Service = "agent",
                ErrorType = RefusedErrorType,
                Message = $"{ChannelIds.Voice} {asked}: {reason}"
            });
            return (null, Results.Unauthorized());
        }

        var identity = ((TurnAdmission.Admitted)admission).Identity;
        // Through a household's tunnel the relay names that household on the request, whatever its
        // server sent: nothing is done there for a person of another household. A request on the
        // deployment's own network names none, and nothing it could claim widens what it may ask.
        if (http.Request.Headers[BackCallProtocol.HouseholdHeader].ToString() is { Length: > 0 } tunnelled
            && tunnelled != identity.TenantId)
        {
            logger.LogWarning(
                "Refused a voice {Asked} for household {Named} through household {Household}'s tunnel",
                asked, identity.TenantId, tunnelled);
            metrics.ForHousehold(tunnelled).Publish(new ErrorEvent
            {
                Service = "agent",
                ErrorType = ChatMonitor.WrongHouseholdErrorType,
                Message = $"{ChannelIds.Voice} {asked} through household {tunnelled}'s tunnel named household {identity.TenantId}"
            });
            return (null, Results.StatusCode(StatusCodes.Status403Forbidden));
        }

        return (identity, null);
    }

    // A voice server naming no agent leaves it to the household: its conversation is the voice agent's of the
    // household the speaker is of, whom its turns then go to (ChatMonitor).
    public static async Task<string> AgentAsync(
        string? named, IdentityClaims identity, IAgentDefinitionProvider households, CancellationToken ct) =>
        string.IsNullOrEmpty(named) ? (await households.ForHouseholdAsync(identity.TenantId, ct)).VoiceAgent : named;
}