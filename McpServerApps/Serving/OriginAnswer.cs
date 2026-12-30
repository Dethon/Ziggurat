using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Tools;
using Microsoft.AspNetCore.Http;

namespace McpServerApps.Serving;

// What an app origin answers: a body under its type, the tools' envelope, or a status alone.
public sealed record OriginAnswer(int Status, string? ContentType, byte[] Body)
{
    // What was asked, where the call it answers does not say itself: a later leg of an ask, for a check's report.
    public string? Asked { get; init; }

    public static OriginAnswer Envelope(int status, ToolErrorResult error) => Json(status, error.ToNode());

    public static OriginAnswer Json(int status, JsonNode body) =>
        new(status, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(body.ToJsonString()));

    public static OriginAnswer Page(int status, string html) => new(status, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html));

    public static OriginAnswer Empty(int status) => new(status, null, []);

    // What was refused, where it says so as the tools do: null under 400, and where the body is no envelope of theirs.
    public ToolErrorResult? Refusal
    {
        get
        {
            try
            {
                return Status < 400 || Body.Length == 0 ? null : ToolErrorResult.FromEnvelope(JsonNode.Parse(Body));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                return null;
            }
        }
    }

    // The one answer for every request an origin will not show: no app, nobody let in, nothing there.
    public static async Task NotFoundAsync(HttpContext context)
    {
        var response = context.Response;
        response.StatusCode = StatusCodes.Status404NotFound;
        Guard(response, AppContentPolicy.Closed, NoStore);
        response.ContentType = "text/plain; charset=utf-8";
        await response.WriteAsync("Not found.", context.RequestAborted);
    }

    // Under the origin's policy. Kept by nobody between unless caching says otherwise: most of it is one viewer's.
    public async Task SendAsync(HttpContext context, string policy, string caching = NoStore)
    {
        var response = context.Response;
        response.StatusCode = Status;
        Guard(response, policy, caching);
        if (ContentType is null)
        {
            return;
        }

        response.ContentType = ContentType;
        response.ContentLength = Body.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await response.Body.WriteAsync(Body, context.RequestAborted);
        }
    }

    private const string NoStore = "no-store";

    private static void Guard(HttpResponse response, string policy, string caching)
    {
        response.Headers.ContentSecurityPolicy = policy;
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.CacheControl = caching;
        response.Headers["Referrer-Policy"] = "no-referrer";
    }
}