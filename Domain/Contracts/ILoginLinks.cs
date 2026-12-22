using Domain.DTOs.Channel;

namespace Domain.Contracts;

// The browse server's one-time links, as the login tools ask for them. Where the links point, how
// long they live and what opening one does are the server's; who may be handed one is the tools'.
public interface ILoginHandoffs
{
    // Whether the deployment has a public address to build a link on.
    bool IsConfigured { get; }

    int LinkMinutes { get; }

    // Opens the url in a handoff tab of the person's context — the person being their account's user
    // id — and answers its link, which names the account's household (BrowsePagePath). With inChatClient, the link is also put in a new conversation of
    // the person's chat client, for a turn that cannot show a link itself. The delegation is the
    // agent's for this handoff, as the call carried it, which every wake the handoff raises carries
    // back: without one the wakes act for nobody. Throws PersonStateUnreadableException when the
    // person's saved logins will not open.
    Task<string> BeginAsync(
        Account person, ConversationContext context, string url, bool inChatClient, string? delegation, CancellationToken ct);

    // Puts the page the browse session has open at the url in the person's hands, as it stands, and answers its
    // link as BeginAsync does. `what` is told them on the link's page. Null where the session has no such page.
    Task<string?> HandOverAsync(
        Account person, ConversationContext context, string sessionId, string url, string what, bool inChatClient,
        string? delegation, CancellationToken ct);
}

public interface ILoginsPages
{
    // A link to the page listing the person's logins, for them alone, by their account's user id, under
    // their account's household.
    Task<string> MintAsync(Account person, CancellationToken ct);
}