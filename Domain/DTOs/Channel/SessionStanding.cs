using JetBrains.Annotations;

namespace Domain.DTOs.Channel;

// What the accounts service says of a session it was asked about, on the channel it was asked for: whoever acts
// for a person with no session check in front of it reads one of these and nothing else. A service that could
// not be asked says none of them (an AccountsUnavailableException), so an outage is never taken for an end.
[PublicAPI]
public abstract record SessionStanding
{
    private SessionStanding()
    {
    }

    // Theirs still, with a fresh assertion to act on.
    public sealed record Live(ResolvedAccount Person) : SessionStanding;

    // It stands, and its household is let in nowhere until it is resumed: nothing is done for them, and nothing
    // kept for them is undone. The person is named for a caller whose own refusal comes later and says why.
    public sealed record Suspended(ResolvedAccount Person) : SessionStanding;

    // Signed out, revoked, its person disabled, or nobody on that channel.
    public sealed record Ended : SessionStanding;
}