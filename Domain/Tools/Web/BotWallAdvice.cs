using Domain.Contracts;

namespace Domain.Tools.Web;

// A check standing where the page should be, as the browse tools tell it: a browse and an action alike.
internal static class BotWallAdvice
{
    public static string StatusOf(BotWall wall) => wall.Kind switch
    {
        BotWallKind.Refused => "blocked",
        BotWallKind.Button => "click_through",
        _ => "captcha_required"
    };

    public static string HintOf(BotWall wall) => wall.Kind switch
    {
        BotWallKind.Refused =>
            $"The site's protection ({wall.Vendor}) turned this browser away, and will again: what is told is its refusal. "
            + "Do not retry or look for a way around it; use another source, or tell the person.",
        BotWallKind.Button =>
            $"A page with one button ({wall.Vendor}) stands where the page should be. Click it with web_action to go on: "
            + "it leads to the site's home page, so browse the page you wanted afterwards. If an action led here, what "
            + "it was to do may not have happened: check before repeating it.",
        _ => $"A check for programs ({wall.Vendor}) stands where the page should be, and it is a person's to answer. "
             + "Do not solve it or browse the page again: use another source, or hand the person the page with web_handoff."
    };
}