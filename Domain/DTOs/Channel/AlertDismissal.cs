using Domain.DTOs.Voice;

namespace Domain.DTOs.Channel;

// Who asks for what rings on people's chat clients and Telegram to stop: a household, as the verified call
// named it, and the person in it, or nobody in particular for a guest at one of its satellites. The body of the
// agent's internal route, which the timers server asks for its ./dismiss and is answered with the alerts that were
// stopped. Under /internal, which the proxy never routes, behind the credential the agent dials that server with.
public sealed record AlertDismissal(string TenantId, Account? Person)
{
    public const string Path = "/internal/alerts/dismiss";

    // A timer is its household's, and anyone's there to stop. An alarm says how somebody is, and on their channels
    // it is its people's alone.
    public bool MayStop(ChannelAlertNotification alert) =>
        alert.Kind == AnnounceKind.Timer
            ? alert.TenantId == TenantId
            : Person is { } person && alert.People.Contains(person);
}