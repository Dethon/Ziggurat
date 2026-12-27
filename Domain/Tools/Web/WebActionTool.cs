using System.Text.Json.Nodes;
using Domain.Contracts;

namespace Domain.Tools.Web;

public record WebActionToolResult(JsonNode Envelope, ViewedImage? Image);

public class WebActionTool(IWebBrowser browser)
{
    public const string Name = "web_action";

    // Where a call names the files a page is to be given: this server has only its own (/web), and whoever calls
    // it brings the rest there (FileArguments).
    public const string UploadedFiles =
        """{"mount":"/web","argument":"value","when":{"action":"upload"},"list":"steps"}""";

    // What the tool does and what comes back. The verbs are the `action` enum and `value` says
    // what each takes; when to type rather than fill, and when `force` is allowed, are the
    // web-browsing skill's — the essay on the flag lived here and cost every request of every
    // conversation, web or not.
    protected const string Description =
        """
        Acts on an element of the current page by its ref, on the page itself (a key, a scroll, a
        wait, back), or runs several `steps`. Returns a diff of what changed, with the refs the
        change added; an action that navigated returns the new page's snapshot and opening text.
        """;

    protected async Task<WebActionResult> ExecuteAsync(
        string sessionId,
        string? @ref,
        WebActionType action,
        string? value,
        string? endRef,
        bool force,
        bool acceptDialog,
        CancellationToken ct,
        int? x = null,
        int? y = null,
        int? toX = null,
        int? toY = null)
    {
        // A place is both of its numbers, and is given in place of a ref, never beside one.
        if ((x is null) != (y is null) || (x is not null && !string.IsNullOrEmpty(@ref)))
        {
            return new WebActionResult(
                sessionId, WebActionStatus.InvalidRequest, null, false, null,
                "A point is x and y together, in place of ref: act on an element by its ref, or on a place of "
                + "the screenshot by its x and y.");
        }

        if ((toX is null) != (toY is null)
            || (toX is not null && (action is not WebActionType.Drag || !string.IsNullOrEmpty(endRef)))
            || (action is WebActionType.Drag && x is not null && toX is null))
        {
            return new WebActionResult(
                sessionId, WebActionStatus.InvalidRequest, null, false, null,
                "A drag ends at endRef, or at toX and toY together, points of the screenshot; one that starts at a "
                + "point ends at a point.");
        }

        // A ref's shape says which tool it was meant for, so the other namespace is turned away by
        // name here — the mirror of view_image refusing e-3 — rather than failing to be found.
        if (new[] { @ref, endRef }.Where(ImageRef.IsImageRef).ToList() is { Count: > 0 } foreign)
        {
            return new WebActionResult(
                sessionId, WebActionStatus.NotAnElementRef, null, false, null,
                $"{string.Join(", ", foreign)} "
                + $"{(foreign.Count == 1 ? "is not an element ref" : "are not element refs")}. "
                + "Element refs look like e-1 and come from web_snapshot; "
                + "i-style refs name pictures, and view_image is what looks at those.");
        }

        var request = new WebActionRequest(
            SessionId: sessionId,
            Ref: @ref,
            Action: action,
            Value: value,
            EndRef: endRef,
            Force: force)
        {
            AcceptDialog = acceptDialog,
            Point = x is { } px && y is { } py ? new PagePoint(px, py) : null,
            EndPoint = toX is { } tx && toY is { } ty ? new PagePoint(tx, ty) : null
        };

        return await browser.ActionAsync(request, ct);
    }

    public const int MaxSteps = 12;

    // Several actions in one call: a form's fields were a call each, and each call a turn of the model. The
    // run ends where going on would act on a guess: a step that failed, one that led to another page (the
    // refs after it belonged to the page left), one whose question the page was answered Cancel.
    protected async Task<JsonNode> ExecuteStepsAsync(
        string sessionId, IReadOnlyList<WebActionStep> steps, CancellationToken ct)
    {
        if (steps.Count > MaxSteps)
        {
            return ToolError.Create(
                ToolError.Codes.InvalidArgument,
                $"{steps.Count} steps are more than one call takes ({MaxSteps}).",
                "Send them in two calls; the second sees what the first changed.");
        }

        var done = new List<WebActionResult>();
        foreach (var step in steps)
        {
            var result = await ExecuteAsync(
                sessionId, step.Ref, step.Action, step.Value, step.EndRef, force: false, acceptDialog: false, ct);
            if (result.Status is not WebActionStatus.Success)
            {
                var error = ToJson(result with
                {
                    Dialogs = [.. done.SelectMany(step => step.Dialogs), .. result.Dialogs],
                    Downloads = [.. done.SelectMany(step => step.Downloads), .. result.Downloads]
                });
                error["failedStep"] = done.Count + 1;
                error["stepsDone"] = done.Count;
                error["stepsNotRun"] = steps.Count - done.Count - 1;
                if (done.Count > 0)
                {
                    error["changesSoFar"] = Told(done);
                }

                return error;
            }

            done.Add(result);
            var stopped = result switch
            {
                { NavigationOccurred: true } =>
                    "The page navigated, and the refs of the steps after it belonged to the page it left.",
                _ when result.Dialogs.Any(PageDialogs.IsACancelledQuestion) =>
                    "The page asked a question and it was answered Cancel, so the steps after it were not run.",
                _ => null
            };
            if (stopped is not null && done.Count < steps.Count)
            {
                return answer(stopped);
            }
        }

        return answer(null);

        JsonNode answer(string? stopped)
        {
            var response = ToJson(done[^1] with
            {
                Snapshot = Told(done),
                Note = null,
                Dialogs = [.. done.SelectMany(result => result.Dialogs)],
                Downloads = [.. done.SelectMany(result => result.Downloads)]
            });
            response["stepsDone"] = done.Count;
            if (stopped is not null)
            {
                response["stepsNotRun"] = steps.Count - done.Count;
                response["stopped"] = stopped;
            }

            return response;
        }
    }

    // The screen as the action left it, beside its answer: on a map or a drawing the diff says nothing, and every
    // step was a second call to see. A failed action has none, and a failed picture takes nothing from the answer.
    protected async Task<WebActionToolResult> WithScreenshotAsync(string sessionId, JsonNode answer, CancellationToken ct)
    {
        if (answer["status"]?.GetValue<string>() != "success")
        {
            return new WebActionToolResult(answer, null);
        }

        var shot = await browser.ScreenshotAsync(new ScreenshotRequest(sessionId), ct);
        if (shot is not { Status: ScreenshotStatus.Success, Bytes: { } bytes, MediaType: { } mediaType })
        {
            var (_, message, hint) = WebScreenshotTool.WallOf(shot);
            answer["screenshotError"] = hint is null ? message : $"{message} {hint}";
            return new WebActionToolResult(answer, null);
        }

        // Said to somebody who has not looked.
        answer.AsObject().Remove("lookHint");
        answer["screenshot"] = new JsonObject
        {
            ["screen"] = shot.Screen,
            ["screens"] = shot.Screens,
            ["width"] = shot.Width,
            ["height"] = shot.Height
        };
        return new WebActionToolResult(answer, WebScreenshotTool.Picture(shot, bytes, mediaType));
    }

    // Each step's own answer, in order: a diff says which gesture it is of in its first line, and what the
    // gesture did that the diff cannot show (where a scroll left the page) follows it.
    private static string Told(IEnumerable<WebActionResult> done) =>
        string.Join("\n\n", done
            .Select(result => string.Join('\n', new[] { result.Snapshot, result.Note }.Where(told => !string.IsNullOrEmpty(told))))
            .Where(told => told.Length > 0));

    protected static JsonNode ToJson(WebActionResult result)
    {
        if (result.Status is not WebActionStatus.Success)
        {
            // The two stale-ref walls each name their recovery: a superseded ref's page is still
            // open and refreshing it mints fresh refs; a closed ref's wall names exactly what to
            // browse again.
            var (code, hint, wall) = result.Status switch
            {
                WebActionStatus.SessionNotFound => (
                    ToolError.Codes.SessionNotFound,
                    "The browser session has expired. Call web_browse to start a new session.",
                    (string?)null),
                WebActionStatus.NotAnElementRef => (
                    ToolError.Codes.InvalidArgument,
                    "Act on the element's e- ref; to look at the picture, call view_image with its i- ref.",
                    null),
                WebActionStatus.WithThePerson => (ToolError.Codes.PermissionDenied, null, null),
                WebActionStatus.InvalidRequest => (ToolError.Codes.InvalidArgument, result.Hint, null),
                WebActionStatus.NotActionable => (
                    ToolError.Codes.UnsupportedOperation,
                    result.Hint ?? "Call web_snapshot to see the element's state and what the page wants first.",
                    null),
                WebActionStatus.ElementNotFound => (
                    ToolError.Codes.ElementNotFound,
                    result.Hint ?? "Call web_snapshot to refresh element refs — the page or DOM may have changed.",
                    null),
                WebActionStatus.Timeout => (
                    ToolError.Codes.Timeout,
                    result.Hint ?? "Call web_snapshot to see the page as it is now, then act again.",
                    null),
                // A tab that navigated away from the ref's page is one step past it, and the way
                // back to those refs is the browser's back — "browse it again" here sent a model
                // to the second browse the back action exists to avoid.
                WebActionStatus.RefSuperseded when result.Url is { } current
                                                   && !string.Equals(current, result.RefUrl, StringComparison.Ordinal) => (
                    ToolError.Codes.ElementNotFound,
                    $"To act on {result.RefUrl} again, go back to it with web_action action 'back': "
                    + "it returns that page's fresh refs. Do not browse it anew.",
                    $"That ref belonged to {result.RefUrl}; the tab has since navigated to {current}, "
                    + "which renumbered its refs."),
                WebActionStatus.RefSuperseded => (
                    ToolError.Codes.ElementNotFound,
                    $"Call web_snapshot, or web_browse {result.RefUrl} again, and act with the fresh refs.",
                    $"That ref is out of date: {result.RefUrl} has moved on since it was stamped, "
                    + "renumbering its refs."),
                WebActionStatus.RefClosed => (
                    ToolError.Codes.NotFound,
                    $"Browse {result.RefUrl} again and act with the refs it lists.",
                    $"That ref belonged to {result.RefUrl}, whose tab has since been closed."),
                WebActionStatus.TabClosed => (
                    ToolError.Codes.NotFound,
                    $"Browse {result.Url} again and act on the page as it opens.",
                    $"The page last in front, {result.Url}, has since been closed."),
                WebActionStatus.Unresponsive => (
                    ToolError.Codes.UnsupportedOperation, WebBrowseTool.AnotherSource, null),
                _ => (ToolError.Codes.InternalError, null, null)
            };
            var error = ToolError.Create(
                code,
                wall ?? result.ErrorMessage ?? "Action failed",
                hint);
            error["sessionId"] = result.SessionId;
            error["url"] = result.Url;

            if (result.Snapshot is { Length: > 0 } drawn)
            {
                error["newOnThePage"] = drawn;
            }

            // What the page asked or handed over while the action was failing is still to be told.
            if (PageDialogs.ToJson(result.Dialogs) is { } asked)
            {
                error["dialogs"] = asked;
            }

            if (PageDownloads.ToJson(result.Downloads) is { } handedOver)
            {
                error["downloads"] = handedOver;
            }

            return error;
        }

        var response = new JsonObject
        {
            ["status"] = "success",
            ["sessionId"] = result.SessionId,
            ["url"] = result.Url,
            ["navigationOccurred"] = result.NavigationOccurred
        };

        if (result.Snapshot is not null)
        {
            response["snapshot"] = result.Snapshot;
        }

        if (result.Note is not null)
        {
            response["note"] = result.Note;
        }

        if (result.Look is { } look)
        {
            response["lookHint"] = PageLookAdvice.HintOf(look);
        }

        if (PageDownloads.ToJson(result.Downloads) is { } downloads)
        {
            response["downloads"] = downloads;
            response["downloadHint"] = result.Downloads.Any(download => download.Path is not null)
                ? "The page handed over a file rather than showing one, kept at its `path` for a day: read it there, "
                  + "or copy it to where it should stay."
                : "The page handed over a file rather than showing one, and it was not kept: say which file it is and "
                  + "where it comes from.";
        }

        if (PageDialogs.ToJson(result.Dialogs) is { } dialogs)
        {
            response["dialogs"] = dialogs;
        }

        if (result.Dialogs.Any(PageDialogs.IsACancelledQuestion))
        {
            response["dialogHint"] =
                "The page asked a question and it was answered Cancel, so what it guards has not happened. "
                + "Repeat the same action with acceptDialog only if what the person asked for covers the "
                + "question as the page words it; otherwise ask them.";
        }

        // So the transcript shows what was done as the person.
        if (result.AsPerson)
        {
            response["asMe"] = true;
        }

        // What the page says comes with the answer; a browse is for the rest of a long one, and reads the tab
        // where the action left it. On a person's tab it must say whose: without asMe the same address is the
        // anonymous context's page, and a shop's sign-in page there was handed to the person as a login to
        // redo, after the order had gone through.
        if (result.NavigationOccurred)
        {
            var browse = result.AsPerson
                ? "call web_browse with this URL and asMe: it reads the page as it stands, and without asMe "
                  + "the browse is nobody's and shows a logged-out page"
                : "call web_browse with this URL: it reads the page as it stands";
            if (result.PageText is { Title: { Length: > 0 } title })
            {
                response["title"] = title;
            }

            if (result.PageText is { } opening)
            {
                response["pageText"] = opening.Text;
            }

            response["nextStep"] = result.PageText switch
            {
                { Truncated: false } =>
                    $"Navigated to {result.Url}. pageText is what the page says and the snapshot lists its controls: "
                    + "act on it with the refs there.",
                { Truncated: true } =>
                    $"Navigated to {result.Url}. pageText is only the page's opening and the snapshot lists its "
                    + $"controls. For the rest of its text, {browse}.",
                _ => $"Navigated to {result.Url}. The snapshot above shows interactive refs only, not page text. "
                     + $"If you need to read the page's text, {browse}. "
                     + "If you only need to interact further, use the refs in the snapshot with web_action."
            };

            // The gesture landed and what it led to did not: an error page reads like any other.
            if (result.Wall is { } wall)
            {
                response["wall"] = BotWallAdvice.StatusOf(wall);
                response["wallHint"] = BotWallAdvice.HintOf(wall);
            }
            else if (result.HttpStatus is >= 400 and var refused)
            {
                response["httpStatus"] = refused;
                response["httpHint"] =
                    $"The server answered {refused} for the page this led to, so what is told is its error page. "
                    + "Whatever the action was to do may not have happened: check before repeating it.";
            }
        }

        return response;
    }

}