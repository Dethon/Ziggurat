using Domain.Contracts;

namespace Domain.Tools.Web;

// Said where the text falls short, and nowhere else: a picture costs more than a snapshot, and a model left to
// think of it goes on guessing at refs.
internal static class PageLookAdvice
{
    public static string HintOf(PageLook look) => look.Reason switch
    {
        PageLookReason.NothingChanged =>
            "Nothing a snapshot lists changed. If something should have, look before trying again: web_screenshot.",
        PageLookReason.Drawn =>
            "Much of this screen is drawn (a map, a chart, a plan), which a snapshot does not list: web_screenshot "
            + "shows it, and web_action's x and y act on it.",
        _ => $"{look.Count} controls here have no name: web_screenshot with `marked` shows which is which."
    };
}