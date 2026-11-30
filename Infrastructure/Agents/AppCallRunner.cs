using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.Monitor;
using Domain.Security;
using Domain.Tools;
using Domain.Tools.FileSystem.Bridge;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Agents;

// A built app's read or write, for the viewer the accounts service vouches for — or, for a check, the
// person the agent's own token for the call that ran it names (CheckCallVerifier) — and the app the apps
// server names: through the building agent's mounts as a turn of it would see them, every call signed as
// the viewer (ViewerRegistryCache over ViewerRegistries), a read the file tool's own (AppRead), a write
// the file tool's own or the bridge's action call (AppWrite). Whether a write came from a check is this verification's alone to say.
//
// The household decides on every call whether the agent acts for the viewer at all, as for a turn
// (HouseholdStanding): the assertion an app session holds may be five minutes old.
public sealed class AppCallRunner(
    AssertionVerifier assertions, CheckCallVerifier checks, HouseholdStanding standing, ViewerRegistryCache registries, VfsBridgeSettings bridge,
    ILogger<AppCallRunner> logger)
{
    // Null where who reads or writes is not believed (AppViewerCredential): an assertion that is none, a forgery, out
    // of date, another channel's, the guest's or nobody's; a check's call token that is not this agent's for
    // the apps server, naming a person; or both at once. Who reads is that person, of their household, and
    // nothing else the request says.
    public async Task<AppCallAnswer?> AnswerAsync(
        string? assertion, string? checkCallToken, string operation, AppCallRequest request, CancellationToken ct)
    {
        var admission = await AppViewerCredential.VerifyAsync(assertion, checkCallToken, AppChannels.Apps, assertions, checks, ct);
        if (admission is not TurnAdmission.Admitted { Identity: { Account: not null } viewer })
        {
            logger.LogWarning("Refused app {AppId}'s {Operation}: its {Proof} is {Reason}", request.App.Id, operation,
                checkCallToken is null ? "assertion" : "check's call token",
                admission is TurnAdmission.Refused { Reason: var reason } ? reason : "the guest's");
            return null;
        }

        if (await standing.RefusalAsync([viewer.TenantId], viewer, ct) is { } refusal)
        {
            return AppCallAnswer.Refused(Refused(refusal));
        }

        ViewerRegistryLease lease;
        try
        {
            lease = await registries.LeaseAsync(viewer, request.App.Agent, ct);
        }
        catch (AgentNotFoundException)
        {
            return AppCallAnswer.Refused(ToolError.PermissionDenied(
                $"The household no longer has {request.App.Agent}, the agent that built this app, so the app reads and writes nothing.",
                "Build the app again with one of the household's agents."));
        }

        await using (lease)
        {
            var registry = lease.Registry;
            // A check presses every button its page has, once a viewport, so its call writes nowhere: decided here,
            // from the credential this verified, never from anything the request says.
            var call = checkCallToken is null ? registry.Call(viewer, bridge.MaxFileBytes) : registry.MockedCall(viewer, bridge.MaxFileBytes);
            return AppCalls.Operations.IsWrite(operation)
                ? await new AppWrite(call, request.App.Writes, registry.Offline).RunAsync(operation, request.Arguments, ct)
                : await new AppRead(call, request.App.Reads, registry.Offline).RunAsync(operation, request.Arguments, ct);
        }
    }

    // Only a standing that could not be read is worth asking again; every other refusal holds until somebody
    // changes it, as it does for a turn (ConversationGroup.RefuseByStandingAsync).
    internal static ToolErrorResult Refused(StandingRefusal refusal) => refusal switch
    {
        StandingRefusal.Suspended => ToolError.PermissionDenied(
            "The household is suspended, so its apps read and write nothing.", "Nothing to do here: the operator resumes a household."),
        StandingRefusal.Disabled => ToolError.PermissionDenied(
            "This person is disabled in the household, so the household's apps read and write nothing for them.",
            "An owner of the household enables them again."),
        StandingRefusal.SugaryOff => ToolError.PermissionDenied(
            "Sugary is turned off for the household, so this call was refused.",
            "An owner of the household turns Sugary back on on the Features page."),
        StandingRefusal.Unchecked => ToolError.TransientDependency(
            "Whether the household lets this through could not be read just now, so nothing was read or written.",
            "Try again in a moment."),
        _ => throw new ArgumentOutOfRangeException(nameof(refusal), refusal, "Every standing refusal is answered.")
    };
}