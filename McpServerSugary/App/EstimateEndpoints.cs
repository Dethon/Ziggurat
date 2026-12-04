using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.Monitor;
using Domain.Tools.Sugary.Estimation;
using Mcp.Hosting;
using McpServerSugary.Channel;
using McpServerSugary.Clips;
using McpServerSugary.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace McpServerSugary.App;

// The app's estimate, answered by a turn of the sugary agent. The request is the standalone app's
// form and the answer its estimate, each with one field more: the conversation the first estimate
// opened, which the app sends back with her answers so they are the next turn of it.
public static class EstimateEndpoints
{
    public static void MapEstimateEndpoints(this IEndpointRouteBuilder api)
    {
        // The proxy's session cookie is SameSite=Lax, so a cross-site form post never carries it and is
        // refused before it gets here; and no other origin reads the answer, since nothing here
        // allows one to.
        api.MapPost("/estimates", EstimateAsync).DisableAntiforgery();
    }

    // The form is read here rather than bound, so the route matches whatever a caller sends: a bound
    // form would make a JSON post not match at all, and be told the route does not exist. Each turn
    // acts for the person the proxy named, and only they may answer the estimate it opened.
    private static async Task<IResult> EstimateAsync(
        HttpRequest request, Person person, SugaryChannel channel, UploadStore uploads, OpenEstimates estimates,
        HouseholdAgentCatalogue agents, SugarySettings settings, ClipProcessor clips, ILogger<ClipProcessor> logger,
        ILoggerFactory loggers, CancellationToken ct)
    {
        if (!request.HasFormContentType)
        {
            return Problem(StatusCodes.Status400BadRequest, "Send the meal as a form.");
        }

        var form = await MediaIntake.ReadFormAsync(request, settings.Uploads, ct);
        string? field(string name) => form.TryGetValue(name, out var value) ? value.ToString() : null;
        var photos = form.Files.GetFiles("photos");
        var filmed = form.Files.GetFiles("clip");

        if (field("conversationId") is { Length: > 0 } conversation)
        {
            return await FollowUpAsync(
                person, conversation, photos, filmed, field, channel, estimates, Log(loggers), ct);
        }

        var description = field("description");
        if (photos.Count == 0 && filmed.Count == 0 && string.IsNullOrWhiteSpace(description))
        {
            return Problem(StatusCodes.Status400BadRequest, "Add a photo or a clip, or describe the meal.");
        }

        var agent = await SugaryAgent.OfAsync(person, agents, settings, Log(loggers), ct);
        var prepared = await MediaIntake.PrepareAsync(
            photos, filmed, agent, EstimatedThing.Meal, settings.Uploads, clips, logger, ct);
        if (prepared is not MediaIntake.Prepared.Ready ready)
        {
            return ((MediaIntake.Prepared.Refused)prepared).Problem;
        }

        var review = ReviewOf("Meal", description, photos.Count == 0 && ready.Clip is not null);
        var opened = estimates.Open(person.Account, review);
        var attachments = await MediaIntake.StoreAsync(opened, ready, uploads, ct);
        var turn = MealTurn.Text(new MealInput(
            photos.Count, description, field("clarifications"), field("language"), field("counted"),
            Filmed: ready.Clip is not null));
        return Answer(
            await channel.AskAsync(
                person.Account, person.Assertion, opened, turn, MealEstimateSchema.Format, attachments, patch: null,
                review, ct),
            opened, Log(loggers));
    }

    // Her answers continue the conversation the first estimate opened, whose first message the agent
    // still holds with her photos and words; hydration puts the photos back on the way to the model,
    // so they are neither stored nor sent again.
    private static async Task<IResult> FollowUpAsync(
        Person person, string conversation, IReadOnlyList<IFormFile> photos, IReadOnlyList<IFormFile> clips,
        Func<string, string?> field, SugaryChannel channel, OpenEstimates estimates, ILogger log,
        CancellationToken ct)
    {
        // Refused before the conversation is asked for, since continuing it starts its window again.
        if (photos.Count > 0 || clips.Count > 0)
        {
            return Problem(StatusCodes.Status400BadRequest, photos.Count > 0
                ? "Answers go without photos: the estimate already has this meal's photos."
                : "Answers go without a clip: the estimate already has this meal's clip.");
        }

        if (estimates.TryContinue(person.Account, conversation) is not { } review)
        {
            return Problem(StatusCodes.Status410Gone,
                "This estimate is no longer open, so the meal has to be estimated again.");
        }

        var turn = MealTurn.FollowUp(new MealFollowUp(field("clarifications"), field("counted"), field("language")));
        return Answer(
            await channel.AskAsync(
                person.Account, person.Assertion, conversation, turn, MealEstimateSchema.Format, [], patch: null, review,
                ct),
            conversation, log);
    }

    private static ILogger Log(ILoggerFactory loggers) => loggers.CreateLogger("McpServerSugary.App.Estimates");

    private static IResult Answer(TurnReply reply, string conversation, ILogger log) => reply is TurnReply.Answered answered
        ? Read(answered.Text, conversation, log)
        : TurnFailures.Of(reply,
            "The estimating agent is not connected right now. Try again in a moment, or count this meal by hand.",
            "The estimate took too long. Try again, or count this meal by hand.");

    private const int ReviewTitleLength = 48;

    // Every estimate is read back in WebChat, named after her words: the sidebar shows the meal or
    // the food, not the prompt the turn's text is. Cut at a word, so the row stays one line.
    internal static ReviewCopy ReviewOf(string kind, string? description, bool filmedOnly)
    {
        var words = string.Join(' ', (description ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (words.Length == 0)
        {
            return new ReviewCopy { Title = filmedOnly ? $"{kind} video" : $"{kind} photo" };
        }

        if (words.Length > ReviewTitleLength)
        {
            var cut = words[..ReviewTitleLength];
            var space = cut.LastIndexOf(' ');
            words = $"{(space > 0 ? cut[..space] : cut)}\u2026";
        }

        return new ReviewCopy { Title = $"{kind}: {words}" };
    }

    // Why the answer could not be read is for the log; the app says it in her language, so the
    // problem carries no English sentence for it to show.
    private static IResult Read(string reply, string conversation, ILogger log)
    {
        try
        {
            return Results.Ok(EstimateResponse.Of(MealEstimateReply.Read(reply), conversation));
        }
        catch (UnreadableEstimateException e)
        {
            log.LogWarning(e, "The estimate for {Conversation} could not be read", conversation);
            return Problem(StatusCodes.Status502BadGateway, "");
        }
    }

    private static IResult Problem(int status, string detail) => Results.Problem(detail, statusCode: status);
}

// The estimate as the standalone app answered it, and the conversation her answers continue.
public record EstimateResponse(
    IReadOnlyList<EstimatedItem> Items,
    Interval Total,
    IReadOnlyList<ClarifyingQuestion> Questions,
    IReadOnlyList<string> Notes,
    string ConversationId)
{
    public static EstimateResponse Of(MealEstimate estimate, string conversation) =>
        new(estimate.Items, estimate.Total, estimate.Questions, estimate.Notes, conversation);
}