using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Tools;
using Microsoft.Playwright;

namespace McpServerApps.Checks;

// What the page was answered, read for what it says of the page alone: what was written is the server's
// (CheckWrites). An answer in the tools' envelope is the page's to handle, so its console line is dropped;
// anything else 400 or worse (no session's 404, nobody answering) is a failed request.
public sealed partial class AppChecks
{
    // A read (POST /_vfs/<operation>) or an ask (POST /_ask) the preview's library made, on the preview itself.
    private static bool IsOn(string url, string preview, string path) =>
        string.Equals(OriginOf(url), preview, StringComparison.OrdinalIgnoreCase)
        && new Uri(url).AbsolutePath.StartsWith(path, StringComparison.Ordinal);

    // What CheckWrites records as it answers it: a write, or a word about notifications.
    private static bool IsRecorded(string url, string preview) =>
        IsOn(url, preview, $"{AppNotifications.OriginPath}/")
        || (IsOn(url, preview, $"{AppCalls.OriginPath}/") && WriteOperation(url) is not null);

    // The write a /_vfs/<operation> on the preview is, or null for a read.
    private static string? WriteOperation(string url) =>
        new Uri(url).AbsolutePath[(AppCalls.OriginPath.Length + 1)..] is var operation && AppCalls.Operations.IsWrite(operation)
            ? operation
            : null;

    // Under 400 its body is never waited for: a page need not read it.
    private static async Task WrittenAsync(IResponse response, ViewportRun seen)
    {
        if (response.Status < 400)
        {
            return;
        }

        if (CheckWrites.IsRefusal(response.Status, await AnswerAsync(response)))
        {
            seen.EnvelopeUrls.Enqueue(response.Url);
        }
        else
        {
            seen.Failed.Enqueue(new FailedRequest(response.Request.Method, response.Url, response.Status, null));
        }
    }

    private static async Task<FailedAsk?> FailedAskAsync(IResponse response, ViewportRun seen)
    {
        if (await AnswerAsync(response) is { } answer && ReadFailedAsk(response.Status, response.Request.PostData, answer) is { } failed)
        {
            seen.EnvelopeUrls.Enqueue(response.Url);
            return failed;
        }

        seen.Failed.Enqueue(new FailedRequest(response.Request.Method, response.Url, response.Status, null));
        return null;
    }

    // Null where the answer is no envelope: no JSON (the origin's 404 page), or fields not of the envelope's types
    // (FromEnvelope reads them as strings). An envelope naming no code is still a failure: internal_error.
    internal static FailedAsk? ReadFailedAsk(int status, string? asked, string answer)
    {
        try
        {
            var body = JsonNode.Parse(answer);
            return ToolErrorResult.FromEnvelope(body) is { } failed
                ? new FailedAsk(status, AskedText(asked), failed.ErrorCode, failed.Message, failed.Hint,
                    TextAt(body, AppAsks.ReplyField), TextAt(body, AppAsks.FailureField))
                : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? TextAt(JsonNode? body, string name) =>
        body?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    // Null for a page that went away before the answer was read (Playwright throws).
    private static async Task<string?> AnswerAsync(IResponse response)
    {
        try
        {
            return await response.TextAsync();
        }
        catch (PlaywrightException)
        {
            return null;
        }
    }

    private const int MaxAskedText = 200;

    // The ask's text as its wire names it (AppAskRequest, read with JSON's web names).
    private static readonly string _askedTextField = JsonNamingPolicy.CamelCase.ConvertName(nameof(AppAskRequest.Text));

    // What the page asked, when it asked in JSON (an ask with images is a form, its text left unsaid), clipped.
    private static string? AskedText(string? body)
    {
        try
        {
            using var read = JsonDocument.Parse(body ?? "");
            return ClippedAsk(Text(read.RootElement, _askedTextField));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // An ask's text as the report shows it.
    internal static string? ClippedAsk(string? text) => text is { Length: > MaxAskedText } ? $"{text[..MaxAskedText]}…" : text;

    // A page gone before the body was read leaves the why unsaid.
    private static async Task<RefusedRead> RefusedAsync(IResponse response)
    {
        var operation = new Uri(response.Url).AbsolutePath[(AppCalls.OriginPath.Length + 1)..];
        var path = PathOf(response.Request.PostData);
        try
        {
            using var envelope = JsonDocument.Parse(await response.TextAsync());
            return new RefusedRead(operation, path, Text(envelope.RootElement, "errorCode"), Text(envelope.RootElement, "message"));
        }
        catch (Exception ex) when (ex is PlaywrightException or JsonException)
        {
            return new RefusedRead(operation, path, null, null);
        }
    }

    private static readonly string[] _pathArguments = ["filePath", "basePath", "path", "directoryPath"];

    private static string? PathOf(string? arguments)
    {
        try
        {
            using var read = JsonDocument.Parse(arguments ?? "");
            return _pathArguments.Select(name => Text(read.RootElement, name)).FirstOrDefault(path => path is not null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}