using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs.Channel;
using Domain.Tools;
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
// reads, forwarded as a page's are with no writes at all, and notifications to that same person, which
// AppNotifier judges again. Any other call is refused.
public sealed class BackgroundRuns(
    NotificationDevices devices, AppStandings standings, ScriptRunner runner, AgentCalls agent, AppNotifier notifier,
    AppsSettings settings, ILogger<BackgroundRuns> logger)
{
    public async Task RunAsync(BuiltApp app, Account person, CancellationToken ct)
    {
        if (await StandingAsync(app, person, ct) is not { Opening: { App: var now, Served: var served }, Proof: var proof }
            || served.Manifest.Background is not { Script: var path })
        {
            return;
        }

        var limit = settings.Background.MaxScriptBytes;
        if (AppBackground.ReadScript(path, await served.RepositoryFileAsync(path, limit + 1, ct), limit)
            is not AppScriptRead.Read { Text: var script })
        {
            logger.LogWarning("App {App} serves no background script that can be run", now.Id);
            return;
        }

        var end = await runner.RunAsync(ScriptLibrary.With(script),
            (name, args, running) => AnswerAsync(now, person, served.Manifest, proof, name, args, running), ct);
        if (end.Outcome != ScriptEnd.Done)
        {
            // How, never what: the script's error and console hold what it read.
            logger.LogInformation("A background run of app {App} ended as {Outcome}", now.Id, end.Outcome);
        }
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

    private Task<ScriptAnswer> AnswerAsync(
        BuiltApp app, Account person, AppManifest granted, ViewerProof proof, string name, JsonNode? args, CancellationToken ct) =>
        name switch
        {
            _ when AppCalls.Operations.IsRead(name) => ReadAsync(app, granted, proof, name, args, ct),
            AppNotifications.Operations.Notify => NotifyAsync(app, person, args, ct),
            _ => Task.FromResult<ScriptAnswer>(new ScriptAnswer.Refused(ToolError.PermissionDenied(
                "A background script reads and notifies, and makes no other call: it changes nothing.",
                "Do it from the app's page, when the person taps.")))
        };

    private async Task<ScriptAnswer> ReadAsync(
        BuiltApp app, AppManifest granted, ViewerProof proof, string operation, JsonNode? args, CancellationToken ct)
    {
        if (args is not JsonObject arguments
            || JsonSerializer.SerializeToUtf8Bytes(arguments).Length > AppCalls.MaxArgumentBytes)
        {
            return new ScriptAnswer.Refused(ToolError.Result(ToolError.Codes.InvalidArgument,
                $"A read takes one object of its arguments, at most {AppCalls.MaxArgumentBytes} bytes."));
        }

        var scope = new AppCallScope { Id = app.Id, Agent = app.BuildingAgent, Reads = granted.Reads };
        var answer = await agent.CallAsync(operation, scope, arguments, proof, ct);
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

    private async Task<ScriptAnswer> NotifyAsync(BuiltApp app, Account person, JsonNode? args, CancellationToken ct)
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

        return await notifier.SendAsync(app, person, notification, ct) switch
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

        return ToolError.TransientDependency("The household could not be read just now.", "Read again at the next run.").ToNode();
    }
}