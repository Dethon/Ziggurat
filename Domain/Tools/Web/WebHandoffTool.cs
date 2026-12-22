using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.Channel;

namespace Domain.Tools.Web;

// The page the agent is on, given to the person for the one thing that is theirs to do on it, and taken back as
// they leave it. A login goes through web_login, in a tab the agent never had.
public class WebHandoffTool(ILoginHandoffs handoffs)
{
    public const string Name = "web_handoff";

    public const int MaxWhatLength = 200;

    protected const string Description =
        """
        Hands the person a page open here, as it stands, by a one-time link to a live view of it, for a step that
        is theirs: a captcha, a card. Nothing else reaches the page until they press Done.
        """;

    protected async Task<JsonObject> RunAsync(
        ConversationContext? context, string? sessionId, string url, string what, string? delegation, CancellationToken ct)
    {
        if (context is not null && WebLoginTool.RefuseFire(context, "hand over a page",
                "Say in your report what the page wants of the person, and that asking you directly will hand it to them.") is { } fire)
        {
            return fire;
        }

        var resolution = LoginLinks.Resolve(context, handoffs.IsConfigured);
        if (resolution is PersonResolution.Refused refused)
        {
            return refused.Error;
        }

        if (!LoginLinks.IsWebUrl(url, out var uri))
        {
            return ToolError.Create(ToolError.Codes.InvalidArgument, "Only an http or https page can be handed over.");
        }

        var asked = string.Join(' ', what.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (asked.Length is 0 or > MaxWhatLength)
        {
            return ToolError.Create(
                ToolError.Codes.InvalidArgument,
                $"`what` is the one thing the person is to do on the page, in at most {MaxWhatLength} characters: it is shown to them there.");
        }

        var voice = context!.Origin.ChannelId == ChannelIds.Voice;
        var link = sessionId is null
            ? null
            : await handoffs.HandOverAsync(((PersonResolution.Found)resolution).Account, context, sessionId, url, asked,
                inChatClient: voice, delegation, ct);
        if (link is null)
        {
            return ToolError.Create(
                ToolError.Codes.NotFound,
                $"No page at {url} is open here to hand over.",
                "Pass the url the last browse or action answered with. A page not open yet is browsed first; one that wants a login goes through web_login.");
        }

        var answer = new JsonObject { ["status"] = "handoff_started", ["site"] = uri.Host };
        if (voice)
        {
            answer["deliveredTo"] = "webchat";
            answer["hint"] = "The link is in a new WebChat conversation for them. Tell them to open WebChat and what to do "
                             + "there, and stop; you are woken here, on this satellite, when they press Done.";
        }
        else
        {
            answer["link"] = link;
            answer["expiresInMinutes"] = handoffs.LinkMinutes;
            answer["hint"] = "Give the person this link, say what to do on it, and stop. It works once; you are woken in this "
                             + "conversation when they press Done, with the page as they left it.";
        }

        return answer;
    }
}