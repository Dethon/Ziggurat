using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// web_snapshot, the numbered capture every snapshot-answering call stamps through, and web_action's diff.
public partial class PlaywrightWebBrowser
{
    public async Task<SnapshotResult> SnapshotAsync(SnapshotRequest request, CancellationToken ct = default)
    {
        try
        {
            // Only the page-less form falls to the tab last touched, which a parallel browse may have moved.
            // A look at a page keeps the refs on it (web-browsing.md): only a new document draws all new ones.
            Task<SnapshotResult> capture(TabWorkContext ctx) => CaptureSnapshotAsync(request, ctx);
            var stamping = StampPolicy.AugmentUnlessNavigated(RefNamespace.Element);
            // A ref names its tab, as it does for an action.
            var outcome = request switch
            {
                { Near: { } near } => await _sessions.OnRefAsync(request.SessionId, near, stamping, capture, ct),
                { ForUrl: { } url } => await _sessions.OnUrlAsync(
                    request.SessionId, url, await ContextForAsync(request.Person), stamping, capture, ct),
                _ => await _sessions.OnCurrentTabAsync(request.SessionId, stamping, capture, ct)
            };

            return outcome switch
            {
                TabOutcome<SnapshotResult>.Ran ran => ran.Result,
                TabOutcome<SnapshotResult>.Superseded superseded => new SnapshotResult(
                    request.SessionId, superseded.CurrentUrl, null, 0,
                    $"Ref {request.Near} belongs to a page this tab has left.")
                {
                    Refusal = SnapshotRefusal.RefGone
                },
                TabOutcome<SnapshotResult>.Closed closed => new SnapshotResult(
                    request.SessionId, closed.Url, null, 0, "That tab has been closed.")
                {
                    Refusal = SnapshotRefusal.TabClosed
                },
                TabOutcome<SnapshotResult>.Unresponsive hung => new SnapshotResult(
                    request.SessionId, hung.Url, null, 0, UnresponsiveMessage(hung.Url))
                {
                    Refusal = SnapshotRefusal.Unresponsive
                },
                TabOutcome<SnapshotResult>.WithThePerson theirs => new SnapshotResult(
                    request.SessionId, theirs.Url, null, 0, WithThePersonMessage(theirs.Url))
                {
                    Refusal = SnapshotRefusal.WithThePerson
                },
                TabOutcome<SnapshotResult>.AddressedTabGone gone => new SnapshotResult(
                    request.SessionId, gone.Url, null, 0,
                    $"The page at {gone.Url} is no longer open in this session.")
                {
                    Refusal = SnapshotRefusal.TabClosed
                },
                _ => NoSnapshotSession(request)
            };
        }
        catch (Exception ex) when (IsConnectionClosed(ex))
        {
            // The page went with the connection, and a reconnect would only give a blank one: drop the session
            // and send the caller back to web_browse. Actions and screenshots do the same.
            _sessions.Remove(request.SessionId);
            return NoSnapshotSession(request);
        }
        catch (Exception ex)
        {
            return new SnapshotResult(request.SessionId, null, null, 0, ex.Message);
        }
    }

    private static SnapshotResult NoSnapshotSession(SnapshotRequest request) =>
        new(request.SessionId, null, null, 0, "Session not found. Use web_browse first.") { Refusal = SnapshotRefusal.NoSession };

    private async Task<SnapshotResult> CaptureSnapshotAsync(SnapshotRequest request, TabWorkContext ctx)
    {
        AccessibilitySnapshotService.SnapshotCaptureResult? captured = null;
        await ctx.StampAsync(async start =>
        {
            captured = await _snapshotService.CaptureAsync(
                ctx.Page, request.Selector, request.SessionId,
                startNumber: start, augmentRefs: ctx.AugmentRefs, near: request.Near);
            return captured.Stamped;
        });

        if (captured!.Refusal is { } refusal)
        {
            return new SnapshotResult(request.SessionId, ctx.Page.Url, null, 0, null) { Refusal = refusal };
        }

        // A find reads and numbers the whole page: the cut is of what is told, not of what is numbered.
        var found = request.Find is { } sought ? SnapshotFind.Lines(captured.Snapshot, sought) : null;
        return new SnapshotResult(
            request.SessionId, ctx.Page.Url, found ?? captured.Snapshot,
            found is null ? captured.RefCount : SnapshotFind.RefCount(found), null)
        {
            SelectorMatches = captured.Matched,
            // A part of the page was asked for by somebody who knows what is in it.
            Look = request is { Selector: null, Find: null, Near: null }
                ? await PageLooks.OfAsync(ctx.Page, captured.Snapshot)
                : null
        };
    }

    private async Task<string> CaptureNumberedAsync(string sessionId, TabWorkContext ctx, string? selector)
    {
        var snapshot = "";
        await ctx.StampAsync(async start =>
        {
            var result = await _snapshotService.CaptureAsync(
                ctx.Page, selector, sessionId, startNumber: start, augmentRefs: ctx.AugmentRefs);
            snapshot = result.Snapshot;
            return result.Stamped;
        });
        return snapshot;
    }

    // The page as it stood before a gesture, each line counted: its tree without refs, and its readable text.
    // ActedIn is the document the gesture's element is in, whose words the diff reads beside the page's own.
    internal sealed record PageBefore(
        Dictionary<string, int> TreeLines, Dictionary<string, int> TextLines, BoundedFrame ActedIn, string? FocusedRef,
        ILookup<string, string> RefsByLine);

    // Lines that read as they did under another number: a control the page drew anew, or one that came to stand
    // for the next item of its list. The diff's two sides cancel out, and nobody was told the number had gone.
    private static IReadOnlyList<string> Renumbered(
        PageBefore before, IReadOnlyList<string> afterLines, IReadOnlyCollection<string> added)
    {
        var standing = afterLines.Select(SnapshotLine.RefOf).OfType<string>().ToHashSet();
        var held = before.RefsByLine.SelectMany(refs => refs).ToHashSet();
        return
        [
            .. afterLines.Except(added).Where(line =>
                SnapshotLine.RefOf(line) is { } now
                && !held.Contains(now)
                && before.RefsByLine[Compared(line)].Any(old => !standing.Contains(old)))
        ];
    }

    private const int MaxRenumberedLines = 40;

    // A page that lists nothing has no line, not one that is empty.
    private static string[] LinesOf(string snapshot) => snapshot.Length == 0 ? [] : snapshot.Split('\n');

    private static Dictionary<string, int> CountLines(IEnumerable<string> lines) =>
        lines.GroupBy(line => line).ToDictionary(group => group.Key, group => group.Count());

    private static IReadOnlyList<string> TextLines(string text) =>
        [.. text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0)];

    // Each line of `after` past the count `before` held of it, in the order the page gives them.
    private static List<string> Surplus(
        IEnumerable<string> after, IReadOnlyDictionary<string, int> before, Func<string, string> key)
    {
        var allowance = new Dictionary<string, int>(before);
        var surplus = new List<string>();
        foreach (var line in after)
        {
            var k = key(line);
            if (allowance.GetValueOrDefault(k) > 0)
            {
                allowance[k]--;
            }
            else
            {
                surplus.Add(line);
            }
        }

        return surplus;
    }

    // A line as two captures are compared: without its ref, and without where the keyboard is, which every
    // click moves and the answer says apart.
    internal static string Compared(string line)
    {
        var said = SnapshotLine.WithoutRef(line);
        return said.EndsWith(FocusedMark, StringComparison.Ordinal) ? said[..^FocusedMark.Length] : said;
    }

    private const string FocusedMark = " [focused]";

    private static string? FocusedLine(IEnumerable<string> lines) =>
        lines.FirstOrDefault(line => line.EndsWith(FocusedMark, StringComparison.Ordinal));

    // Words a page writes into an element with no role are in no tree line, so the diff says them itself.
    private const int MaxTextLines = 15;
    private const int MaxTextLineLength = 300;

    private const string NoVisibleChanges = "[no visible changes]";

    // A gesture made to change something that changed nothing told. The keyboard gone to a field is what a click on
    // one is for.
    private static bool ShouldHaveChanged(WebActionType action, string diff, string afterSnapshot) =>
        action is WebActionType.Click or WebActionType.Hold or WebActionType.Drag
        && diff.EndsWith(NoVisibleChanges, StringComparison.Ordinal)
        && !System.Text.RegularExpressions.Regex.IsMatch(
            FocusedLine(afterSnapshot.Split('\n')) ?? "", @"^\s*- (textbox|searchbox|combobox|spinbutton)\b");

    private static string BuildSnapshotDiff(
        PageBefore before, string afterSnapshot, IReadOnlyList<string> afterText, string? actedRef,
        string gesture)
    {
        var afterLines = LinesOf(afterSnapshot);
        var afterCounts = CountLines(afterLines.Select(Compared));

        var actedLine = actedRef is null ? null : afterLines.FirstOrDefault(line => SnapshotLine.RefOf(line) == actedRef);

        var removed = before.TreeLines
            .SelectMany(kv =>
                Enumerable.Repeat(kv.Key, Math.Max(0, kv.Value - afterCounts.GetValueOrDefault(kv.Key))))
            .ToList();
        var added = Surplus(afterLines, before.TreeLines, Compared);

        // What an added line already names is told there, with its ref.
        var appeared = Surplus(afterText, before.TextLines, line => line)
            .Where(text => !added.Any(line => line.Contains($"\"{text.Replace("\"", "\\\"")}\"")))
            .ToList();

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"[{gesture}]");
        if (actedLine is not null)
        {
            sb.AppendLine($"[after: {actedLine.TrimStart()}]");
        }

        var renumbered = Renumbered(before, afterLines, added);

        // Where the next key goes, when it is not what was acted on: a Tab, or a page that moves it on its own.
        var focusedLine = FocusedLine(afterLines);
        if (focusedLine is not null && focusedLine != actedLine && SnapshotLine.RefOf(focusedLine) != before.FocusedRef)
        {
            sb.AppendLine($"[focus on: {focusedLine.TrimStart()[..^FocusedMark.Length]}]");
        }

        if (removed.Count == 0 && added.Count == 0 && appeared.Count == 0 && renumbered.Count == 0)
        {
            sb.AppendLine(NoVisibleChanges);
            return sb.ToString().TrimEnd();
        }

        sb.AppendLine();
        foreach (var line in removed)
        {
            sb.Append("- ");
            sb.AppendLine(line);
        }
        foreach (var line in added)
        {
            sb.Append("+ ");
            sb.AppendLine(line);
        }

        if (renumbered.Count > 0)
        {
            sb.AppendLine("new refs, in place of the ones these had:");
            foreach (var line in renumbered.Take(MaxRenumberedLines))
            {
                sb.Append("* ");
                sb.AppendLine(line);
            }

            if (renumbered.Count > MaxRenumberedLines)
            {
                sb.AppendLine($"(and {renumbered.Count - MaxRenumberedLines} more: web_snapshot lists them)");
            }
        }

        if (appeared.Count > 0)
        {
            sb.AppendLine("text appeared:");
            foreach (var text in appeared.Take(MaxTextLines))
            {
                sb.Append("> ");
                sb.AppendLine(text.Length > MaxTextLineLength ? text[..MaxTextLineLength] + "..." : text);
            }

            if (appeared.Count > MaxTextLines)
            {
                sb.AppendLine($"(and {appeared.Count - MaxTextLines} more lines: web_browse reads the page)");
            }
        }

        return sb.ToString().TrimEnd();
    }
}