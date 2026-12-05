using Domain.Agents;
using Domain.DTOs.Channel;
using Domain.Monitor;
using Infrastructure.Clients.Video;
using Mcp.Hosting;
using McpServerSugary.Clips;
using McpServerSugary.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace McpServerSugary.App;

// What is estimated from what she sent, said in each refusal: a meal, or a food for the pantry, and
// what she can do instead of a photo.
public sealed record EstimatedThing(string Noun, string Otherwise)
{
    public static EstimatedThing Meal { get; } = new("meal", "count it by hand");
    public static EstimatedThing Food { get; } = new("food", "type its numbers in");
}

// The photos and clip of an estimate — a meal's or a pantry food's — read from the app's form, judged
// and made ready before anything is kept or sent, so a photo the model would choke on costs neither a
// turn nor a file, and a model that cannot see never answers as if nothing was sent.
public static class MediaIntake
{
    public abstract record Prepared
    {
        private Prepared()
        {
        }

        public sealed record Refused(IResult Problem) : Prepared;

        public sealed record Ready(IReadOnlyList<IFormFile> Photos, PreparedClip.Ready? Clip) : Prepared;
    }

    // A phone's clip is larger than a web server takes in one request unless told, so these routes
    // are told how large an estimate may be; the clip's own ceiling is checked once it is read.
    public static Task<IFormCollection> ReadFormAsync(HttpRequest request, UploadSettings uploads, CancellationToken ct)
    {
        var limit = ClipUpload.MaxRequestBytes(uploads);
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } body)
        {
            body.MaxRequestBodySize = limit;
        }

        return request.ReadFormAsync(new FormOptions { MultipartBodyLengthLimit = limit }, ct);
    }

    public static async Task<Prepared> PrepareAsync(
        IReadOnlyList<IFormFile> photos, IReadOnlyList<IFormFile> filmed, AgentCatalogEntry? agent, EstimatedThing what,
        UploadSettings uploads, ClipProcessor clips, ILogger logger, CancellationToken ct)
    {
        if ((PhotoUpload.Refusal(photos, uploads)
             ?? ClipUpload.Refusal(filmed, uploads)
             ?? PhotoUpload.ModelRefusal(photos, filmed.Count > 0, agent, what)) is { } refusal)
        {
            return new Prepared.Refused(Problem(StatusCodes.Status400BadRequest, refusal));
        }

        if (filmed.Count == 0)
        {
            return new Prepared.Ready(photos, null);
        }

        // Read and made small before anything is kept, so a clip too long or not a clip at all is
        // refused with nothing stored and nothing sent, like a photo.
        try
        {
            return await clips.PrepareAsync(filmed[0], ct) switch
            {
                PreparedClip.Refused refused => new Prepared.Refused(Problem(StatusCodes.Status400BadRequest, refused.Reason)),
                PreparedClip.Ready ready => new Prepared.Ready(photos, ready),
                var other => throw new InvalidOperationException($"No answer for a clip prepared as {other}.")
            };
        }
        catch (VideoToolsUnavailableException e)
        {
            logger.LogError(e, "A {What}'s clip could not be read", what.Noun);
            return new Prepared.Refused(Problem(StatusCodes.Status500InternalServerError,
                $"Clips cannot be read on this server right now. Take a photo instead, or describe the {what.Noun}."));
        }
    }

    // The photos cross to the agent as references to this store, never as bytes on the turn, so the
    // conversation's history stays the size of its words (ADR-0020).
    public static async Task<IReadOnlyList<AttachmentReference>> StoreAsync(
        string conversation, Prepared.Ready ready, UploadStore uploads, CancellationToken ct) =>
    [
        .. await PhotoUpload.StoreAsync(conversation, ready.Photos, uploads, ct),
        .. ready.Clip is null ? [] : await ClipUpload.StoreAsync(conversation, ready.Clip, uploads, ct)
    ];

    private static IResult Problem(int status, string detail) => Results.Problem(detail, statusCode: status);
}

// Every way a turn of the app's ends without an answer, said the same for an estimate, a label and a
// pantry food. A 503 would read in the app as "the model is not set up", so a missing agent is a bad
// gateway. The agent's own error is logged by the channel and answered with no detail, which the app
// says in her language as something that went wrong.
public static class TurnFailures
{
    public static IResult Of(TurnReply reply, string notListening, string tookTooLong) => reply switch
    {
        // A turn the agent refused for the household (Sugary off, its key refused, out of credit) is
        // forbidden with the refusal's code, which the app says in her language with who can fix it.
        TurnReply.Failed failed when RefusalAnswers.CodeOf(failed.Reason) is { } code =>
            Results.Problem(code, statusCode: StatusCodes.Status403Forbidden),
        TurnReply.Failed => Results.Problem("", statusCode: StatusCodes.Status502BadGateway),
        TurnReply.Unanswered => Results.Problem("The model returned no answer.", statusCode: StatusCodes.Status502BadGateway),
        TurnReply.NotListening => Results.Problem(notListening, statusCode: StatusCodes.Status502BadGateway),
        TurnReply.TimedOut => Results.Problem(tookTooLong, statusCode: StatusCodes.Status504GatewayTimeout),
        _ => throw new InvalidOperationException($"No answer for a turn that ended as {reply}.")
    };
}