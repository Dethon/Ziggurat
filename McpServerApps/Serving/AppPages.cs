using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Tools;
using McpServerApps.Asks;
using McpServerApps.Checks;
using McpServerApps.Notifications;
using McpServerApps.Settings;
using McpServerApps.Store;
using McpServerApps.ViewerSettings;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;

namespace McpServerApps.Serving;

// Every request the proxy hands an app origin: which app is read from the Host (AppOrigin, by the
// id), who is asking from the app session the origin's own cookie names (AppViewers, which sends a page
// opened with none to the app sign-in and completes it on the way back). The published origin serves
// the served commit, to its author and, while the household shares it as an app space, to every member
// of its household; the preview the working tree, to its author alone (AppAccess). Anyone else,
// and anything that is no app, gets one answer, byte for byte, so a stranger cannot tell an app that
// exists from one that does not.
public sealed class AppPages(
    BuiltAppStore store, AppViewers viewers, AppAccess access, AgentCalls agent, AgentAsks asks, AppErrorReports reports,
    NotificationRequests notifications, ViewerSettingsRequests viewerSettings, AppsSettings settings, TimeProvider clock)
{
    // A page's writes, counted per app session (a check's per viewport, so its page writes as at any one size)
    // before anything is forwarded; reads are not.
    private readonly SessionMinutes _writes = new(clock, settings.Writes.PerSessionPerMinute);

    private static readonly FileExtensionContentTypeProvider _types = new()
    {
        Mappings = { [".mjs"] = "text/javascript", [".webmanifest"] = "application/manifest+json", [".wasm"] = "application/wasm" }
    };

    public async Task ServeAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        var request = context.Request;
        var origin = AppOrigin.Parse(request.Host.Value ?? "", settings.AppsDomain);
        var reading = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);
        if (origin is not null && reading && store.IsRemoved(origin.Id))
        {
            await RemovedAsync(context);
            return;
        }

        if (origin is not null && HttpMethods.IsPost(request.Method)
            && request.Path.Value is { } path && path.StartsWith($"{AppCalls.OriginPath}/", StringComparison.Ordinal)
            && !store.IsRemoved(origin.Id))
        {
            await CallAsync(context, origin, path[$"{AppCalls.OriginPath}/".Length..]);
            return;
        }

        if (origin is not null && HttpMethods.IsPost(request.Method) && request.Path.Value == AppErrors.OriginPath
            && !store.IsRemoved(origin.Id))
        {
            await ReportAsync(context, origin);
            return;
        }

        if (origin is not null && HttpMethods.IsPost(request.Method) && request.Path.Value == AppAsks.OriginPath
            && !store.IsRemoved(origin.Id))
        {
            await AskAsync(context, origin);
            return;
        }

        if (origin is not null && HttpMethods.IsPost(request.Method)
            && request.Path.StartsWithSegments(AppNotifications.OriginPath, out var about)
            && !store.IsRemoved(origin.Id))
        {
            await ViewersOwnAsync(context, origin, about.Value?.TrimStart('/') ?? "",
                AppNotifications.Operations.All, notifications.AnswerAsync);
            return;
        }

        if (origin is not null && HttpMethods.IsPost(request.Method)
            && request.Path.StartsWithSegments(AppViewerSettings.OriginPath, out var picked)
            && !store.IsRemoved(origin.Id))
        {
            await ViewersOwnAsync(context, origin, picked.Value?.TrimStart('/') ?? "",
                AppViewerSettings.Operations.All, viewerSettings.AnswerAsync);
            return;
        }

        if (origin is null || !reading)
        {
            await NotFoundAsync(context);
            return;
        }

        if (request.Path.Value == AppSignIn.CallbackPath)
        {
            await viewers.CompleteAsync(context, origin);
            return;
        }

        ServedFiles served;
        AppSession session;
        switch (await SettleAsync(request, origin, ct))
        {
            case Settled.ViewerUnchecked:
                await AppViewers.AnswerAsync(context, StatusCodes.Status503ServiceUnavailable, AppViewers.SignInUnchecked);
                return;
            // A page opened by nobody is sent to sign in whether or not its app exists, and learns nothing by it.
            case Settled.Nobody when IsNavigation(request) && await viewers.SendToSignInAsync(context):
                return;
            case Settled.AccessUnchecked:
                await AppViewers.AnswerAsync(context, StatusCodes.Status503ServiceUnavailable, AccessUnchecked);
                return;
            case Settled.Open open:
                served = open.Served;
                session = open.Session;
                break;
            default:
                await NotFoundAsync(context);
                return;
        }

        var pinned = await served.PinnedAsync(ct);
        var policy = AppContentPolicy.For(served.Manifest, settings.Cdns, pinned);
        // The version a published origin serves, which its worker keeps the app's files under.
        var version = served is CommitFiles { Commit: var commit } ? AppOriginFiles.Version(commit, policy) : null;
        if (version is not null)
        {
            context.Response.Headers[AppOriginFiles.VersionHeader] = version;
        }

        // WebChat is another host's, which an app's own page is not told.
        if (request.Path.Value == AppNotifications.WebChatPath && settings.PublicBaseUrl.Length > 0)
        {
            context.Response.Headers.Location = settings.PublicBaseUrl.TrimEnd('/') + "/";
            await AppAnswerAsync(context, policy, StatusCodes.Status302Found);
            return;
        }

        if (request.Path.StartsWithSegments(AppOriginFiles.Prefix.TrimEnd('/')))
        {
            await GeneratedAsync(context, policy, served, version, ct);
            return;
        }

        if (ServedFiles.Segments(request.Path.Value ?? "/") is not { } segments)
        {
            await AppAnswerAsync(context, policy, StatusCodes.Status404NotFound);
            return;
        }

        var relative = string.Join('/', segments);
        var entry = await served.EntryAsync(relative, ct);
        if (entry is CommittedEntry.Directory)
        {
            if (!(request.Path.Value ?? "/").EndsWith('/'))
            {
                context.Response.Headers.Location = $"{request.PathBase}{request.Path}/{request.QueryString}";
                await AppAnswerAsync(context, policy, StatusCodes.Status308PermanentRedirect);
                return;
            }

            relative = relative.Length == 0 ? "index.html" : $"{relative}/index.html";
            entry = await served.EntryAsync(relative, ct);
        }

        // A client-side route: a page being opened at an address the app has no file for is its own
        // index, which reads the address itself. Anything else missing is missing.
        if (entry is null && IsNavigation(request))
        {
            relative = "index.html";
            entry = await served.EntryAsync(relative, ct);
        }

        if (entry is not CommittedEntry.File { Bytes: var bytes })
        {
            await AppAnswerAsync(context, policy, StatusCodes.Status404NotFound);
            return;
        }

        if (!_types.TryGetContentType(relative, out var type))
        {
            type = "application/octet-stream";
        }

        if (type == "text/html")
        {
            var html = Encoding.UTF8.GetString(bytes);
            policy = AppContentPolicy.For(served.Manifest, settings.Cdns, pinned, InlineImportMaps.Hashes(html));
            bytes = Encoding.UTF8.GetBytes(AppOriginFiles.Inject(html));
        }

        await AppAnswerAsync(context, policy, StatusCodes.Status200OK, type, bytes);
    }

    // A page's read or write of the household (the client library's POST to /_vfs/<operation>): the viewer
    // and the app settled as for a page — the one 404 for anyone who may not open it — then handed to the
    // agent with the reads and writes of the origin's own manifest (the served commit's, or the tree's on
    // the preview) and the assertion the app session holds, renewed just now if it was due. What each
    // operation may do is the agent's to judge. Never kept by anyone between, but a check's write by its record.
    private async Task CallAsync(HttpContext context, AppOrigin origin, string operation)
    {
        var ct = context.RequestAborted;
        if (!FromThisOrigin(context.Request))
        {
            await NotFoundAsync(context);
            return;
        }

        var settled = await SettleAsync(context.Request, origin, ct);
        if (settled is Settled.ViewerUnchecked or Settled.AccessUnchecked)
        {
            var (who, nothing, again) = AppCalls.Operations.IsWrite(operation)
                ? ("writer", "nothing was written", "Write again in a moment.")
                : ("reader", "nothing was read", "Read again in a moment.");
            await CallAnswerAsync(context, AppContentPolicy.Closed, OriginAnswer.Envelope(
                StatusCodes.Status503ServiceUnavailable, ToolError.TransientDependency(
                    settled is Settled.ViewerUnchecked
                        ? $"Who the {who} is could not be checked just now, so {nothing}."
                        : $"Whether this app is shared with the {who} could not be checked just now, so {nothing}.",
                    again)));
            return;
        }

        // An operation this server does not know is none, never a read: the agent may read a name with a `?` in it as a
        // write's, which is counted, may be refused and is kept by a check.
        if (settled is not Settled.Open { Session: var session, Served: var served } open
            || (!AppCalls.Operations.IsRead(operation) && !AppCalls.Operations.IsWrite(operation)))
        {
            await NotFoundAsync(context);
            return;
        }

        var policy = AppContentPolicy.For(served.Manifest, settings.Cdns);
        if (!AppCalls.Operations.IsWrite(operation) || session.Writes is not { } record)
        {
            await CallAnswerAsync(context, policy, (await ForwardedAsync(context, operation, open, arrival: null)).Answer);
            return;
        }

        // A check's write is kept as this server answers it, before the page sees the answer: what the check reports
        // is what was forwarded and answered here, never what the page says or was answered.
        using var arrival = record.ArriveChange();
        var (answer, arguments) = await ForwardedAsync(context, operation, open, arrival);
        arrival.Wrote(CheckWrites.Read(operation, answer.Status, arguments, Encoding.UTF8.GetString(answer.Body)));
        await CallAnswerAsync(context, policy, answer);
    }

    // What a settled read or write is answered, with the arguments it was read with: a write the origin is withheld
    // or one past its rate refused before its body is read (but for a check's record, whose arrival keeps it), a body
    // that is no object of arguments refused, anything else the agent's answer. A write is counted under its app
    // session, a check's under the viewport it arrived in.
    private async Task<(OriginAnswer Answer, JsonObject? Arguments)> ForwardedAsync(
        HttpContext context, string operation, Settled.Open open, CheckWrites.Arrival? arrival)
    {
        var ct = context.RequestAborted;
        var (session, app, served) = (open.Session, open.App, open.Served);
        async Task<JsonObject?> keptAsync() => arrival is not null ? await ArgumentsAsync(context.Request, ct) : null;
        var kind = AppCalls.Operations.IsWrite(operation) ? AppErrors.Kinds.Write : AppErrors.Kinds.Read;
        if (session.Refuses(kind))
        {
            return (CheckRefusals.Answer(kind), await keptAsync());
        }

        if (AppCalls.Operations.IsWrite(operation) && open.WritesWithheld is { } withheld)
        {
            return (OriginAnswer.Envelope(
                withheld.ErrorCode == ToolError.Codes.TransientDependency
                    ? StatusCodes.Status503ServiceUnavailable
                    : StatusCodes.Status422UnprocessableEntity, withheld), await keptAsync());
        }

        var cookie = context.Request.Cookies[AppSessions.CookieName] ?? "";
        if (AppCalls.Operations.IsWrite(operation)
            && !_writes.Admitted(arrival is null ? cookie : $"{cookie} viewport {arrival.Viewport}"))
        {
            return (OriginAnswer.Envelope(StatusCodes.Status429TooManyRequests, AppCalls.WritesCapped(_writes.Limit)), await keptAsync());
        }

        if (await ArgumentsAsync(context.Request, ct) is not { } arguments)
        {
            return (OriginAnswer.Envelope(StatusCodes.Status400BadRequest,
                ToolError.Result(ToolError.Codes.InvalidArgument,
                    $"A read's or a write's body is one JSON object of its arguments, at most {AppCalls.MaxArgumentBytes} bytes.")), null);
        }

        var scope = new AppCallScope
        {
            Id = app.Id, Agent = app.BuildingAgent, Reads = served.Manifest.Reads, Writes = served.Manifest.Writes
        };
        return (await agent.CallAsync(operation, scope, arguments, session.Proof, ct), arguments);
    }

    // A page's ask of its assistant (the client library's POST to /_ask): the viewer and the app settled as
    // for a read — the one 404 for anyone who may not open it, before anything of the ask is looked at —
    // then sent to the building agent and waited on (AgentAsks). Never kept by anyone between.
    private async Task AskAsync(HttpContext context, AppOrigin origin)
    {
        var ct = context.RequestAborted;
        if (!FromThisOrigin(context.Request))
        {
            await NotFoundAsync(context);
            return;
        }

        switch (await SettleAsync(context.Request, origin, ct))
        {
            case Settled.ViewerUnchecked or Settled.AccessUnchecked:
                await CallAnswerAsync(context, AppContentPolicy.Closed, OriginAnswer.Envelope(
                    StatusCodes.Status503ServiceUnavailable, ToolError.TransientDependency(
                        "Who is asking, or whether this app is shared with them, could not be checked just now, so nothing was asked.",
                        "Ask again in a moment.")));
                return;
            case Settled.Open { Session: var session, App: var app, Served: var served }:
                await CallAnswerAsync(context, AppContentPolicy.For(served.Manifest, settings.Cdns),
                    session.Refuses(AppErrors.Kinds.Ask)
                        ? CheckRefusals.Answer(AppErrors.Kinds.Ask)
                        : await asks.AskAsync(context.Request, app, session, served, ct));
                return;
            default:
                await NotFoundAsync(context);
                return;
        }
    }

    // A page's word about what is its viewer's own here: their notifications (POST /_notifications/<operation>,
    // NotificationRequests) and their settings (POST /_settings/<operation>, ViewerSettingsRequests). The viewer
    // and the app are settled as for a read — the one 404 for anyone who may not open it, and for what is no
    // operation — then it is answered. Never kept by anyone between.
    private async Task ViewersOwnAsync(
        HttpContext context, AppOrigin origin, string operation, IReadOnlyList<string> operations,
        Func<string, HttpRequest, BuiltApp, AppSession, CancellationToken, Task<OriginAnswer>> answer)
    {
        var ct = context.RequestAborted;
        if (!FromThisOrigin(context.Request))
        {
            await NotFoundAsync(context);
            return;
        }

        switch (await SettleAsync(context.Request, origin, ct))
        {
            case Settled.ViewerUnchecked or Settled.AccessUnchecked:
                await CallAnswerAsync(context, AppContentPolicy.Closed, OriginAnswer.Envelope(
                    StatusCodes.Status503ServiceUnavailable, ToolError.TransientDependency(
                        "Who is asking, or whether this app is shared with them, could not be checked just now, so nothing was done.",
                        "Try again in a moment.")));
                return;
            case Settled.Open { Session: var session, App: var app, Served: var served }
                when operations.Contains(operation, StringComparer.Ordinal):
                await CallAnswerAsync(context, AppContentPolicy.For(served.Manifest, settings.Cdns),
                    await answer(operation, context.Request, app, session, ct));
                return;
            default:
                await NotFoundAsync(context);
                return;
        }
    }

    // A runtime error a page of the app reports (the client library's POST to /_errors): the viewer and the
    // app settled as for a read — the one 404 for anyone who may not open it — then kept on that app alone,
    // stamped with who reported it, on which origin, from which browser and when (AppErrorReports).
    private async Task ReportAsync(HttpContext context, AppOrigin origin)
    {
        var ct = context.RequestAborted;
        if (!FromThisOrigin(context.Request))
        {
            await NotFoundAsync(context);
            return;
        }

        switch (await SettleAsync(context.Request, origin, ct))
        {
            case Settled.ViewerUnchecked:
                await AppViewers.AnswerAsync(context, StatusCodes.Status503ServiceUnavailable, AppViewers.SignInUnchecked);
                return;
            case Settled.AccessUnchecked:
                await AppViewers.AnswerAsync(context, StatusCodes.Status503ServiceUnavailable);
                return;
            case Settled.Open { Session: var session, App: var app, Served: var served }:
                await reports.ReportAsync(context, app, session, served, ct);
                return;
            default:
                await NotFoundAsync(context);
                return;
        }
    }

    // Who is asking and what of the origin they may have, settled the one way for a page, a read and a
    // report: the viewer before whether the app is there, so nobody learns whether an app exists by asking;
    // then whether this viewer may open it and what the origin serves them (AppAccess). Each caller says
    // how it answers each outcome.
    private async Task<Settled> SettleAsync(HttpRequest request, AppOrigin origin, CancellationToken ct)
    {
        var viewer = await viewers.ViewerAsync(request, origin, ct);
        if (viewer == AppViewer.Unchecked)
        {
            return Settled.ViewerUnchecked.Instance;
        }

        if (viewer is not AppViewer.Person { Session: var session })
        {
            return Settled.Nobody.Instance;
        }

        return await access.OfAsync(session.Person, session.Proof, origin, ct) switch
        {
            AppOpening.Open open => new Settled.Open(session, open.App, open.Served, open.Approval switch
            {
                ApprovalReading.Unreadable => _approvalUnreadable,
                ApprovalReading.Refused => _approvalRefused,
                _ => null
            }),
            AppOpening.Unchecked => Settled.AccessUnchecked.Instance,
            _ => Settled.Closed.Instance
        };
    }

    private abstract record Settled
    {
        // WritesWithheld: why the origin writes nothing (its approval was not read), null where it writes what it is served.
        public sealed record Open(AppSession Session, BuiltApp App, ServedFiles Served, ToolErrorResult? WritesWithheld = null) : Settled;

        // Who is asking could not be checked just now.
        public sealed record ViewerUnchecked : Settled
        {
            public static readonly ViewerUnchecked Instance = new();
        }

        // No app session on this origin.
        public sealed record Nobody : Settled
        {
            public static readonly Nobody Instance = new();
        }

        // No such app, one this viewer may not open, or nothing served there yet: the one 404.
        public sealed record Closed : Settled
        {
            public static readonly Closed Instance = new();
        }

        // Whether the app is shared with this viewer could not be read just now.
        public sealed record AccessUnchecked : Settled
        {
            public static readonly AccessUnchecked Instance = new();
        }
    }

    // What a write is answered while the author's published origin is open on an approval not read.
    private static readonly ToolErrorResult _approvalUnreadable = ToolError.TransientDependency(
        "Whether an owner approved this app's writes could not be checked just now, so nothing was written.",
        "Write again in a moment.");

    private static readonly ToolErrorResult _approvalRefused = ToolError.PermissionDenied(
        "Whether an owner approved this app's writes could not be read on this session, so nothing was written.",
        "Reload the app to sign in again; while it is shared it writes only what an owner approved.");

    // Plain and self-contained, as the closed policy loads nothing.
    private const string AccessUnchecked =
        """
        <!doctype html>
        <html lang="en">
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Could not open this app</title>
        <h1>Could not open this app right now</h1>
        <p>Whether it is shared with you could not be checked. Try again in a moment.</p>
        </html>
        """;

    // Every app shares the apps domain, so a sibling app's page is same-site: its POST here carries this
    // origin's cookie, and only its Origin header says it is not this origin's own page. A read or a report
    // is taken from this origin's pages alone.
    private static bool FromThisOrigin(HttpRequest request) =>
        Uri.TryCreate(request.Headers.Origin.ToString(), UriKind.Absolute, out var origin)
        && string.Equals(origin.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);

    private static async Task<JsonObject?> ArgumentsAsync(HttpRequest request, CancellationToken ct)
    {
        if (await BodyAsync(request, AppCalls.MaxArgumentBytes, ct) is not { } body)
        {
            return null;
        }

        try
        {
            return body.Length == 0 ? [] : JsonNode.Parse(body) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // A request's body, or null for one longer than max: a body larger is never held.
    internal static async Task<byte[]?> BodyAsync(HttpRequest request, int max, CancellationToken ct)
    {
        if (request.ContentLength > max)
        {
            return null;
        }

        using var body = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, ct)) > 0)
        {
            if (body.Length + read > max)
            {
                return null;
            }

            body.Write(buffer, 0, read);
        }

        return body.ToArray();
    }

    // The agent's answer as it came, under the origin's policy, kept by nothing: a read is one viewer's.
    private static async Task CallAnswerAsync(HttpContext context, string policy, OriginAnswer answer)
    {
        var response = context.Response;
        response.StatusCode = answer.Status;
        response.Headers.ContentSecurityPolicy = policy;
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.CacheControl = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.ContentType = answer.ContentType;
        response.ContentLength = answer.Body.Length;
        await response.Body.WriteAsync(answer.Body, context.RequestAborted);
    }

    // Asked of nobody: a removed app holds nothing to protect, and whoever installed it must hear.
    private static async Task RemovedAsync(HttpContext context)
    {
        var request = context.Request;
        if (request.Path.Value == AppOriginFiles.WorkerPath)
        {
            context.Response.Headers["Service-Worker-Allowed"] = "/";
            await AppAnswerAsync(context, AppContentPolicy.Closed, StatusCodes.Status200OK, "text/javascript; charset=utf-8",
                Encoding.UTF8.GetBytes(AppOriginFiles.RemovedWorker));
            return;
        }

        if (!IsNavigation(request))
        {
            await NotFoundAsync(context);
            return;
        }

        await AppAnswerAsync(context, AppContentPolicy.Closed, StatusCodes.Status410Gone, "text/html; charset=utf-8",
            Encoding.UTF8.GetBytes(AppOriginFiles.RemovedPage));
    }

    // The server's own files under /_app/, which no file of the app's can replace.
    private static async Task GeneratedAsync(HttpContext context, string policy, ServedFiles served, string? version, CancellationToken ct)
    {
        var manifest = served.Manifest;
        var (type, body) = context.Request.Path.Value switch
        {
            AppOriginFiles.ManifestPath => ("application/manifest+json", AppOriginFiles.Manifest(manifest)),
            AppOriginFiles.IconPath => ("image/svg+xml", AppIcon.Svg(manifest, await served.IconDrawingAsync(ct))),
            AppOriginFiles.WorkerPath => ("text/javascript", AppOriginFiles.Worker(version)),
            AppOriginFiles.RegisterPath => ("text/javascript", AppOriginFiles.Register),
            AppOriginFiles.LibraryPath => ("text/javascript", AppOriginFiles.Library),
            AppOriginFiles.ModulePath => ("text/javascript", AppOriginFiles.Module),
            _ => (null, null)
        };
        if (body is null)
        {
            await AppAnswerAsync(context, policy, StatusCodes.Status404NotFound);
            return;
        }

        if (context.Request.Path.Value == AppOriginFiles.WorkerPath)
        {
            // Served below the root, it may still control the whole origin.
            context.Response.Headers["Service-Worker-Allowed"] = "/";
        }

        await AppAnswerAsync(context, policy, StatusCodes.Status200OK, $"{type}; charset=utf-8", Encoding.UTF8.GetBytes(body));
    }

    private static bool IsNavigation(HttpRequest request) =>
        request.Headers["Sec-Fetch-Mode"] == "navigate" || request.Headers.Accept.ToString().Contains("text/html");

    private static async Task AppAnswerAsync(
        HttpContext context, string policy, int status, string? type = null, byte[]? body = null)
    {
        var response = context.Response;
        response.StatusCode = status;
        response.Headers.ContentSecurityPolicy = policy;
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.CacheControl = "no-cache";
        response.Headers["Referrer-Policy"] = "no-referrer";
        if (body is null)
        {
            return;
        }

        response.ContentType = type;
        response.ContentLength = body.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await response.Body.WriteAsync(body, context.RequestAborted);
        }
    }

    // The one answer for every request this server will not show: no app, nobody let in, nothing there.
    private static async Task NotFoundAsync(HttpContext context)
    {
        var response = context.Response;
        response.StatusCode = StatusCodes.Status404NotFound;
        response.Headers.ContentSecurityPolicy = AppContentPolicy.Closed;
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.CacheControl = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.ContentType = "text/plain; charset=utf-8";
        await response.WriteAsync("Not found.", context.RequestAborted);
    }
}