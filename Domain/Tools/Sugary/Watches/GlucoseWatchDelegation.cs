using Domain.DTOs.Channel;
using Domain.DTOs.Sugary;
using Domain.Security;
using Domain.Security.Signing;
using Domain.Tools.Watches;

namespace Domain.Tools.Sugary.Watches;

// The delegation of a watch as Sugary's store holds one. A file that no longer reads asks nothing, and is
// still listed for the operator beside the others.
public static class GlucoseWatchDelegation
{
    public static DelegatedObject Of(StoredGlucoseWatch watch) =>
        WatchDelegation.Of(watch.Id, new DelegatedWatch(
            watch.AgentId, WatchSpec.OrNone(GlucoseWatchSpec.Parse, watch.Spec)?.Prompts ?? [], watch.DeliverTo));

    // The delegation a write carried, if it is the writer's own for this very watch; anything else would
    // fire for nobody, and kept it would only hide that until the fire. Never verified here: that is the
    // agent's, at fire time.
    public static string? KeptFor(string? token, Account writer, string id) =>
        Delegation.Unverified(token) is { Kind: DelegatedObject.Watch } named
        && named.ObjectId == id && named.Subject == writer.UserId && named.TenantId == writer.TenantId
            ? token
            : null;
}