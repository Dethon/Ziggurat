using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs.Channel;
using Domain.Tools;
using McpServerApps.Asks;
using McpServerApps.Notifications;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace McpServerApps.Background;

// One run of an app's background script for one person who turned its notifications on, judged as it
// starts and on nothing kept (AppStandings): on whichever of their sessions still stands, what has ended
// taking its devices with it. The served commit's script runs, under the manifest as this person is granted
// it, so a run reaches what their page would and no more.
//
// Every call it makes is answered here, for that person, whatever the script says of itself: the page's
// reads, forwarded as a page's are with no writes at all, notifications to that same person, which
// AppNotifier judges again, the public pages its app was granted (ScriptFetches), the app's own asks, marked as background ones so the
// agent changes nothing for them (AgentAsks), and what the app remembers for them, kept once the run has ended as it should.
// Any other call is refused.
public sealed class BackgroundRuns(
    NotificationDevices devices, BackgroundStates states, AppStandings standings, ScriptRunner runner,
    ScriptFetches fetches, AgentAsks asks, AgentCalls agent, AppNotifier notifier, BackgroundErrors errors, AppsSettings settings, ILogger<BackgroundRuns> logger)
{
    // One run, as every call it makes is answered.
    private sealed record Run(BuiltApp App, Account Person, ServedFiles Served, ViewerProof Proof, RunState State)
    {
        // As this person is granted it.
        public AppManifest Granted => Served.Manifest;
    }

    // False when none of the script could be run, so its run is still to be made: not when there is none to
    // make, nor however one ended.
    public async Task<bool> RunAsync(BuiltApp app, Account person, CancellationToken ct)
    {
        using var state = states.Open(app, person);
        if (await StandingAsync(app, person, ct) is not { Opening: { App: var now, Served: var served }, Proof: var proof }
            || served.Manifest.Background is not { Script: var path })
        {
            return true;
        }

        var limit = settings.Background.MaxScriptBytes;
        if (AppBackground.ReadScript(path, await served.RepositoryFileAsync(path, limit + 1, ct), limit)
            is not AppScriptRead.Read { Text: var script })
        {
            logger.LogWarning("App {App} serves no background script that can be run", now.Id);
            return true;
        }

        var run = new Run(now, person, served, proof, state);
        var end = await runner.RunAsync(ScriptLibrary.With(script), (name, args, running) => AnswerAsync(run, name, args, running), ct);
        if (end.Outcome == ScriptEnd.Done)
        {
            await state.KeepAsync(ct);
        }
        else
        {
            // How, never what: the script's error and console hold what it read.
            logger.LogInformation("A background run of app {App} ended as {Outcome}", now.Id, end.Outcome);
            if (!end.NeverRan)
            {
                await errors.RecordAsync(now, person, path, script, end, ct);
            }
        }

        return !end.NeverRan;
    }

    // The first of their sessions that stands. One that is over is passed over and its devices forgotten; one
    // nobody can speak for now is no reason to try the next, since what stops it stops them all.
    private async Task<AppStanding.Stands?> StandingAsync(BuiltApp app, Account person, CancellationToken ct)
    {
        var theirs = await devices.OfAsync(app, person, ct);
        foreach (var onSession in theirs.GroupBy(device => device.SessionId))
        {
            switch (await standings.OfAsync(app, person, onSession.Key, ct))
            {
                case AppStanding.Stands stands:
                    return stands;
                case AppStanding.SessionOver:
                    await devices.ForgetAsync(app, [.. onSession], ct);
                    break;
                case AppStanding.AccessOver:
                    await devices.ForgetAsync(app, theirs, ct);
                    return null;
                default:
                    return null;
            }
        }

        return null;
    }

    private Task<ScriptAnswer> AnswerAsync(Run run, string name, JsonNode? args, CancellationToken ct) =>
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

    private Task<ScriptAnswer> FetchAsync(Run run, JsonNode? args, CancellationToken ct) =>
        fetches.GetAsync(
            args is JsonObject { Count: 1 } asked && asked["url"] is JsonValue text && text.TryGetValue<string>(out var url) ? url : null,
            run.Granted.Connect, ct);

    // The page's ask, its images inside its one object: `files`, each a name and its bytes in base64, and
    // what is left the page's own JSON, judged as that is. It ends with the run: `ct` is the run's.
    private async Task<ScriptAnswer> AskAsync(Run run, JsonNode? args, CancellationToken ct)
    {
        if (args is not JsonObject asked || ImagesOf(asked) is not { } images)
        {
            return new ScriptAnswer.Refused(ToolError.Result(ToolError.Codes.InvalidArgument,
                "An ask is one object, the images in its files each a name and its bytes in base64."));
        }

        var json = new JsonObject(asked.Where(field => field.Key != AppAsks.FilesField)
            .Select(field => KeyValuePair.Create(field.Key, field.Value?.DeepClone())));
        var asker = new AppAsker(run.Person, run.Proof) { Wait = settings.Asks.Timeout, Background = true };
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

    private static async Task<ScriptAnswer> RememberedAsync(Run run, CancellationToken ct) =>
        new ScriptAnswer.Value(await run.State.GetAsync(ct) is { } json ? JsonNode.Parse(json) : null);

    // Its JSON as text, so what no JSON can say is refused here like anything else.
    private ScriptAnswer Remember(Run run, JsonNode? args) =>
        args is JsonObject { Count: 1 } set && set["json"] is JsonValue text && text.TryGetValue<string>(out var json)
        && run.State.TrySet(json, settings.Background.MaxStateBytes)
            ? new ScriptAnswer.Value(null)
            : new ScriptAnswer.Refused(ToolError.Result(ToolError.Codes.InvalidArgument,
                $"What is remembered is one JSON value of at most {settings.Background.MaxStateBytes} bytes, nested at most 32 deep.",
                "Keep only what the next run compares with. What was kept before is as it was."));

    private async Task<ScriptAnswer> ReadAsync(Run run, string operation, JsonNode? args, CancellationToken ct)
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

    private async Task<ScriptAnswer> NotifyAsync(Run run, JsonNode? args, CancellationToken ct)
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

        return await notifier.SendAsync(run.App, run.Person, notification, ct) switch
        {
            NotificationOutcome.Told { Devices: var told } => new ScriptAnswer.Value(new JsonObject { ["devices"] = told }),
            NotificationOutcome.Capped { Limit: var limit, FreesAt: var freesAt } =>
                new ScriptAnswer.Refused(AppNotifications.Capped(limit, freesAt)),
            NotificationOutcome.NoDevice => new ScriptAnswer.Refused(AppNotifications.NoDevice),
            _ => new ScriptAnswer.Refused(AppNotifications.NotNow)
        };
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