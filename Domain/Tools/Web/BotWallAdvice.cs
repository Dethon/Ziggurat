using Domain.Contracts;

namespace Domain.Tools.Web;

// A check standing where the page should be, as the browse tools tell it: a browse and an action alike.
internal static class BotWallAdvice
{
    public static string StatusOf(BotWall wall) => wall.Kind is BotWallKind.Refused ? "blocked" : "captcha_required";

    public static string HintOf(BotWall wall) => wall.Kind is BotWallKind.Refused
        ? $"The site's protection ({wall.Vendor}) turned this browser away, and will again: what is told is its refusal. "
          + "Do not retry or look for a way around it; use another source, or tell the person."
        : $"A check for programs ({wall.Vendor}) stands where the page should be, and it is a person's to answer. "
          + "Do not solve it or browse the page again: use another source, or hand the person the page with web_handoff.";
}