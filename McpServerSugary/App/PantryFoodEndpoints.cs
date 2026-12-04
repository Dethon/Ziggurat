using Domain.Agents;
using Domain.Conversations;
using Domain.Tools.Sugary.Estimation;
using Domain.Tools.Sugary.Pantry;
using Mcp.Hosting;
using McpServerSugary.Channel;
using McpServerSugary.Clips;
using McpServerSugary.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace McpServerSugary.App;

// A food for the pantry with no barcode to look up, worked out by a turn of the sugary agent on its
// own model from her words, photos or a clip, as a meal is (user's decision, 2026-12-04). The answer
// fills the new food's sheet, where she checks it and saves it as the model's estimate; it is never
// kept from here. A 422 carries the model's reason when it could not tell one food, which the app
// shows as it came (the model writes it in her language).
public static class PantryFoodEndpoints
{
    public static void MapPantryFoodEndpoints(this IEndpointRouteBuilder api)
    {
        // The proxy's session cookie is SameSite=Lax, so a cross-site form post never carries it.
        api.MapPost("/food-estimates", EstimateFoodAsync).DisableAntiforgery();
    }

    private static async Task<IResult> EstimateFoodAsync(
        HttpRequest request, Person person, SugaryChannel channel, UploadStore uploads, HouseholdAgentCatalogue agents,
        SugarySettings settings, ClipProcessor clips, ILoggerFactory loggers, CancellationToken ct)
    {
        if (!request.HasFormContentType)
        {
            return Problem(StatusCodes.Status400BadRequest, "Send the food as a form.");
        }

        var form = await MediaIntake.ReadFormAsync(request, settings.Uploads, ct);
        var photos = form.Files.GetFiles("photos");
        var filmed = form.Files.GetFiles("clip");
        var description = form["description"].ToString();
        if (photos.Count == 0 && filmed.Count == 0 && string.IsNullOrWhiteSpace(description))
        {
            return Problem(StatusCodes.Status400BadRequest, "Add a photo or a clip, or describe the food.");
        }

        var log = loggers.CreateLogger("McpServerSugary.App.PantryFoods");
        var agent = await SugaryAgent.OfAsync(person, agents, settings, log, ct);
        var prepared = await MediaIntake.PrepareAsync(
            photos, filmed, agent, EstimatedThing.Food, settings.Uploads, clips, log, ct);
        if (prepared is not MediaIntake.Prepared.Ready ready)
        {
            return ((MediaIntake.Prepared.Refused)prepared).Problem;
        }

        // A conversation of its own, never one her answers continue: she corrects the numbers on the
        // sheet. Spelled as WebChat spells one, so its review copy can be shown as a topic (ADR 0046).
        var conversation = ConversationIdGenerator.CreateFor(ConversationIdGenerator.NewTopicId()).ConversationId;
        var attachments = await MediaIntake.StoreAsync(conversation, ready, uploads, ct);
        var turn = PantryFoodTurn.Text(new PantryFoodInput(
            photos.Count, description, form["language"].ToString(), Filmed: ready.Clip is not null));
        var reply = await channel.AskAsync(
            person.Account, person.Assertion, conversation, turn, PantryFoodSchema.Format, attachments, patch: null,
            EstimateEndpoints.ReviewOf("Pantry", description, photos.Count == 0 && ready.Clip is not null), ct);
        return reply is TurnReply.Answered answered
            ? Read(answered.Text, log)
            : TurnFailures.Of(reply,
                "The estimating agent is not connected right now. Try again in a moment, or type the food's numbers in.",
                "The estimate took too long. Try again, or type the food's numbers in.");
    }

    // Not one food is an answer, said as one: 422 with the model's reason, or an empty detail the app
    // words in her language. An answer outside the schema is a failure, like an estimate's.
    private static IResult Read(string reply, ILogger log)
    {
        try
        {
            return PantryFoodReply.Read(reply) switch
            {
                PantryFoodReading.Estimated { Food: var food } => Results.Ok(food),
                PantryFoodReading.NotUnderstood notUnderstood =>
                    Problem(StatusCodes.Status422UnprocessableEntity, notUnderstood.Reason ?? ""),
                var other => throw new InvalidOperationException($"No answer for a pantry food read as {other}.")
            };
        }
        catch (UnreadableEstimateException e)
        {
            log.LogWarning(e, "A pantry food's answer could not be read");
            return Problem(StatusCodes.Status502BadGateway, "");
        }
    }

    private static IResult Problem(int status, string detail) => Results.Problem(detail, statusCode: status);
}