using Domain.DTOs.Channel;
using Domain.Security;

namespace Domain.Tools.Web;

// A handoff as a delegation describes it, a login's or a page's (web_handoff), which are one kind: the turn
// that asked — its agent, its conversation and where it answers — and the site it hands over, read on both
// ends, the agent's off the call it sends and the browse server's off the handoff it keeps. Named by the conversation
// it wakes, the one id both ends know before the server has opened anything.
//
// The wake's words are the handoff's own, spelled here once for both ends, so the agent can tell a
// wake that says them for the delegated site from one a browse server wrote: Done's carry on as the
// person; the link's put the one-time link in front of them, which rides beside the words as the
// fire's report (it is minted by the browse server and no delegation can name it in advance).
public static class LoginDelegation
{
    // The tools whose call leaves a handoff behind.
    public static bool IsLeftBy(string tool) => tool is WebLoginTool.Name or WebHandoffTool.Name;

    // Null for a url no handoff opens — the tool refuses it before anything is delegated.
    public static DelegatedObject? Of(ConversationContext asking, string url) =>
        SiteOf(url) is { } site
            ? DelegatedObject.Of(DelegatedObject.Login, asking.ConversationId,
                new DelegatedLogin(asking.AgentId, asking.ConversationId, asking.Origin, site))
            : null;

    public static string? SiteOf(string url) => LoginLinks.IsWebUrl(url, out var uri) ? uri.Host : null;

    public static string DoneText(string site) =>
        $"[Login handoff finished] The person has logged in to {site} in their own browser and pressed Done. "
        + "Carry on with what they asked, browsing with asMe; do not ask whether they logged in.";

    public static string LinkText(string site) =>
        $"[Login link for {site}] The person asked on a voice satellite for something that needs them logged in "
        + $"to {site}. Give them the link this turn's report carries, and nothing else — once they log in there "
        + "and press Done, the answer comes back on the satellite.";

    // What the person was asked to do is the agent's own words, which a page may have put there: never in these.
    public static string HandedBackText(string site) =>
        $"[Page handed back] The person has finished on the page of {site} they were handed and pressed Done. "
        + "It is as they left it: look at it with web_snapshot, never load it again, and carry on with what they asked.";

    public static string PageLinkText(string site) =>
        $"[Page link for {site}] The person asked on a voice satellite for something that needs them on a page of "
        + $"{site}. Give them the link this turn's report carries, and nothing else — once they finish there "
        + "and press Done, the answer comes back on the satellite.";

    public static bool SaysDone(string words, string site) => words == DoneText(site) || words == HandedBackText(site);

    public static bool SaysLink(string words, string site) => words == LinkText(site) || words == PageLinkText(site);

    public static string LinkReport(string link, int minutes) =>
        $"The link, which opens once and for {minutes} minutes: {link}";
}