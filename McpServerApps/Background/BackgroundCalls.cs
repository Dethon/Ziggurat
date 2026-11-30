using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs.Channel;
using Domain.Tools;
using McpServerApps.Asks;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.AspNetCore.Http;

namespace McpServerApps.Background;

// Every call a background script makes, answered here for its run's person and by its run's proof, whatever
// the script says of itself: the same for the timer's runs (BackgroundRuns) and a check's (BackgroundChecks),
// which differ only in what a run brings (ScriptCaller).
//
// - The page's reads, forwarded as a page's are, with no writes at all.
// - The public pages its app was granted (ScriptFetches).
// - The app's own asks, marked as background ones so the agent changes nothing for them (AgentAsks).
// - Notifications and what it remembers, each the run's own to carry out.
//
// Any other call is refused.
public sealed class BackgroundCalls(ScriptFetches fetches, AgentAsks asks, AgentCalls agent, AppsSettings settings)
{
    internal Task<ScriptAnswer> AnswerAsync(ScriptCaller run, string name, JsonNode? args, CancellationToken ct) =>
        name switch
        {
            _ when AppCalls.Operations.IsRead(name) => ReadAsync(run, name, args, ct),
            AppNotifications.Operations.Notify => NotifyAsync(run, args, ct),
            ScriptLibrary.Fetch => FetchAsync(run, args, ct),
            ScriptLibrary.Ask => AskAsync(run, args, ct),
            ScriptLibrary.GetState => RememberedAsync(run, ct),
            ScriptLibrary.SetState => Task.FromResult(Remember(run, args)),
            _ => Task.FromResult<ScriptAnswer>(new ScriptAnswer.Refused(ToolError.PermissionDenied(
                "A background script reads, fetches, asks, remembers and notifies, and makes no other call: it changes nothing.",
                "Do it from the app's page, when the person taps.")))
        };

    private Task<ScriptAnswer> FetchAsync(ScriptCaller run, JsonNode? args, CancellationToken ct) =>
        fetches.GetAsync(
            args is JsonObject { Count: 1 } asked && asked["url"] is JsonValue text && text.TryGetValue<string>(out var url) ? url : null,
            run.Granted.Connect, ct);

    // The page's ask, its images inside its one object: `files`, each a name and its bytes in base64, and
    // what is left the page's own JSON, judged as that is. It ends with the run: `ct` is the run's.
    private async Task<ScriptAnswer> AskAsync(ScriptCaller run, JsonNode? args, CancellationToken ct)
    {
        if (args is not JsonObject asked || ImagesOf(asked) is not { } images)
        {
            return new ScriptAnswer.Refused(ToolError.Result(ToolError.Codes.InvalidArgument,
                "An ask is one object, the images in its files each a name and its bytes in base64."));
        }

        var json = new JsonObject(asked.Where(field => field.Key != AppAsks.FilesField)
            .Select(field => KeyValuePair.Create(field.Key, field.Value?.DeepClone())));
        var asker = new AppAsker(run.Person, run.Proof) { Wait = run.AskWait(), Background = true };
        var answer = await asks.AskAsync(
            run.App, run.Served, asker, JsonSerializer.SerializeToUtf8Bytes(json), images, arrival: null, ct);
        return answer.Status == StatusCodes.Status200OK
            ? new ScriptAnswer.Value(JsonNode.Parse(answer.Body))
            : new ScriptAnswer.Refused(EnvelopeOf(answer));
    }

    // Null where they are not what they should be.
    private static IReadOnlyList<AppAskUpload>? ImagesOf(JsonObject asked)
    {
        if (!asked.TryGetPropertyValue(AppAsks.FilesField, out var files))
        {
            return [];
        }

        try
        {
            return files.Deserialize<List<AskImage>>(AppNotifications.Json) is { } sent && sent.All(image => image is not null)
                ? [.. sent.Select(image => new AppAskUpload(image.Name, image.Base64))]
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record AskImage
    {
        public required string Name { get; init; }

        public required byte[] Base64 { get; init; }
    }

    private static async Task<ScriptAnswer> RememberedAsync(ScriptCaller run, CancellationToken ct) =>
        new ScriptAnswer.Value(await run.State.GetAsync(ct) is { } json ? JsonNode.Parse(json) : null);

    // Its JSON as text, so what no JSON can say is refused here like anything else.
    private ScriptAnswer Remember(ScriptCaller run, JsonNode? args) =>
        args is JsonObject { Count: 1 } set && set["json"] is JsonValue text && text.TryGetValue<string>(out var json)
        && run.State.TrySet(json, settings.Background.MaxStateBytes)
            ? new ScriptAnswer.Value(null)
            : new ScriptAnswer.Refused(ToolError.Result(ToolError.Codes.InvalidArgument,
                $"What is remembered is one JSON value of at most {settings.Background.MaxStateBytes} bytes, nested at most 32 deep, with no half of a character (a string cut through an emoji).",
                "Keep only what the next run compares with. What was kept before is as it was."));

    private async Task<ScriptAnswer> ReadAsync(ScriptCaller run, string operation, JsonNode? args, CancellationToken ct)
    {
        if (args is not JsonObject arguments
            || JsonSerializer.SerializeToUtf8Bytes(arguments).Length > AppCalls.MaxArgumentBytes)
        {
            return new ScriptAnswer.Refused(ToolError.Result(ToolError.Codes.InvalidArgument,
                $"A read takes one object of its arguments, at most {AppCalls.MaxArgumentBytes} bytes."));
        }

        var scope = new AppCallScope { Id = run.App.Id, Agent = run.App.BuildingAgent, Reads = run.Granted.Reads };
        var answer = await agent.CallAsync(operation, scope, arguments, run.Proof, ct);
        if (answer.Status != StatusCodes.Status200OK)
        {
            return new ScriptAnswer.Refused(EnvelopeOf(answer));
        }

        if (answer.Body.Length > settings.Background.MaxAnswerBytes)
        {
            return new ScriptAnswer.Refused(ToolError.Result(ToolError.Codes.InvalidArgument,
                $"That answer is over the {settings.Background.MaxAnswerBytes} bytes a background script is given at once.",
                "Ask for less: fewer rows, columns or lines, or a smaller file."));
        }

        return new ScriptAnswer.Value(operation == AppCalls.Operations.Blob
            ? new JsonObject { ["base64"] = Convert.ToBase64String(answer.Body), ["contentType"] = answer.ContentType }
            : JsonNode.Parse(answer.Body));
    }

    private async Task<ScriptAnswer> NotifyAsync(ScriptCaller run, JsonNode? args, CancellationToken ct)
    {
        AppNotification? notification;
        try
        {
            notification = args.Deserialize<AppNotification>(AppNotifications.Json);
        }
        catch (JsonException)
        {
            notification = null;
        }

        if (notification is null)
        {
            return new ScriptAnswer.Refused(ToolError.Result(ToolError.Codes.InvalidArgument, AppNotification.Takes));
        }

        if (notification.Problems().ToList() is { Count: > 0 } problems)
        {
            return new ScriptAnswer.Refused(ToolError.Result(ToolError.Codes.InvalidArgument, string.Join(" ", problems)));
        }

        return await run.Notify(notification, ct);
    }

    private static JsonObject EnvelopeOf(OriginAnswer answer)
    {
        try
        {
            if (JsonNode.Parse(answer.Body) is JsonObject envelope && ToolErrorResult.FromEnvelope(envelope) is not null)
            {
                return envelope;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // No envelope: answered as no answer is.
        }

        return ToolError.TransientDependency("That could not be answered just now.", "Try it again at the next run.").ToNode();
    }
}

// One run, as its calls are answered for it: whose, proved how, over which of the app's files (their manifest
// as this person is granted it), and what becomes of what it sets and whom it tells.
internal sealed record ScriptCaller(BuiltApp App, Account Person, ServedFiles Served, ViewerProof Proof)
{
    public AppManifest Granted => Served.Manifest;

    public required ScriptState State { get; init; }

    // A notification already judged to be one (AppNotification.Problems).
    public required Func<AppNotification, CancellationToken, Task<ScriptAnswer>> Notify { get; init; }

    // The longest an ask may wait, as it is asked; its run's end is sooner.
    public required Func<TimeSpan> AskWait { get; init; }
}