using System.Text;
using Domain.Apps;
using McpServerApps.Calls;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;

namespace McpServerApps.Serving;

// Every request the proxy hands an app origin: which app is read from the Host (AppOrigin, by the
// id), who is asking from the app session the origin's own cookie names (AppViewers, which sends a page
// opened with none to the app sign-in and completes it on the way back). The published origin serves
// the served commit, to its author and, while the household shares it as an app space, to every member
// of its household; the preview the working tree, to its author alone (AppAccess). Anyone else,
// and anything that is no app, gets one answer, byte for byte, so a stranger cannot tell an app that
// exists from one that does not. What a page posts back to its origin is PageCalls'.
public sealed class AppPages(BuiltAppStore store, AppViewers viewers, OriginAdmission admission, PageCalls calls, AppsSettings settings)
{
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

        if (origin is not null && HttpMethods.IsPost(request.Method))
        {
            await calls.AnswerAsync(context, origin);
            return;
        }

        if (origin is null || !reading)
        {
            await OriginAnswer.NotFoundAsync(context);
            return;
        }

        if (request.Path.Value == AppSignIn.CallbackPath)
        {
            await viewers.CompleteAsync(context, origin);
            return;
        }

        ServedFiles served;
        switch (await admission.OfAsync(request, origin, ct))
        {
            case Admission.ViewerUnchecked:
                await AppViewers.Unchecked.SendAsync(context, AppContentPolicy.Closed);
                return;
            // A page opened by nobody is sent to sign in whether or not its app exists, and learns nothing by it.
            case Admission.Nobody when IsNavigation(request) && await viewers.SendToSignInAsync(context):
                return;
            case Admission.AccessUnchecked:
                await _accessUnchecked.SendAsync(context, AppContentPolicy.Closed);
                return;
            case Admission.Open open:
                served = open.Served;
                break;
            default:
                await OriginAnswer.NotFoundAsync(context);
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
            type = "text/html; charset=utf-8";
        }

        await AppAnswerAsync(context, policy, StatusCodes.Status200OK, type, bytes);
    }

    // Plain and self-contained, as the closed policy loads nothing.
    private static readonly OriginAnswer _accessUnchecked = OriginAnswer.Page(StatusCodes.Status503ServiceUnavailable,
        """
        <!doctype html>
        <html lang="en">
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Could not open this app</title>
        <h1>Could not open this app right now</h1>
        <p>Whether it is shared with you could not be checked. Try again in a moment.</p>
        </html>
        """);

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
            await OriginAnswer.NotFoundAsync(context);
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

    // An app's own file or one of the server's: a browser asks again each time whether it changed.
    private static Task AppAnswerAsync(HttpContext context, string policy, int status, string? type = null, byte[]? body = null) =>
        new OriginAnswer(status, type, body ?? []).SendAsync(context, policy, "no-cache");
}