using Domain.Contracts;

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
            var outcome = request.ForUrl is { } url
                ? await _sessions.OnUrlAsync(
                    request.SessionId, url, await ContextForAsync(request.Person), stamping, capture, ct)
                : await _sessions.OnCurrentTabAsync(request.SessionId, stamping, capture, ct);

            return outcome switch
            {
                TabOutcome<SnapshotResult>.Ran ran => ran.Result,
                TabOutcome<SnapshotResult>.Closed closed => new SnapshotResult(
                    request.SessionId, null, null, 0,
                    $"That tab has been closed. Browse {closed.Url} again for fresh refs."),
                TabOutcome<SnapshotResult>.Unresponsive hung => new SnapshotResult(
                    request.SessionId, null, null, 0, UnresponsiveMessage(hung.Url)),
                TabOutcome<SnapshotResult>.AddressedTabGone gone => new SnapshotResult(
                    request.SessionId, null, null, 0,
                    $"The page at {gone.Url} is no longer open in this session. Browse it again for fresh refs."),
                _ => new SnapshotResult(request.SessionId, null, null, 0,
                    "Session not found. Use web_browse first.")
            };
        }
        catch (Exception ex) when (IsConnectionClosed(ex))
        {
            // The page went with the connection, and a reconnect would only give a blank one: drop the session
            // and send the caller back to web_browse. Actions and screenshots do the same.
            _sessions.Remove(request.SessionId);
            return new SnapshotResult(request.SessionId, null, null, 0, "Session not found. Use web_browse first.");
        }
        catch (Exception ex)
        {
            return new SnapshotResult(request.SessionId, null, null, 0, ex.Message);
        }
    }

    private async Task<SnapshotResult> CaptureSnapshotAsync(SnapshotRequest request, TabWorkContext ctx)
    {
        AccessibilitySnapshotService.SnapshotCaptureResult? captured = null;
        await ctx.StampAsync(async start =>
        {
            captured = await _snapshotService.CaptureAsync(
                ctx.Page, request.Selector, request.SessionId,
                startNumber: start, augmentRefs: ctx.AugmentRefs);
            return captured.Stamped;
        });

        return new SnapshotResult(
            request.SessionId, ctx.Page.Url, captured!.Snapshot, captured.RefCount, null)
        {
            SelectorMatches = captured.Matched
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

    private static Dictionary<string, int> SnapshotLinesForDiff(string snapshot)
    {
        var counts = new Dictionary<string, int>();
        foreach (var line in snapshot.Split('\n').Select(StripRefs))
        {
            counts[line] = counts.GetValueOrDefault(line) + 1;
        }
        return counts;
    }

    internal static string StripRefs(string line)
        => System.Text.RegularExpressions.Regex.Replace(line, @"\s*\[ref=e-\d+\]", "");

    private static string BuildSnapshotDiff(
        Dictionary<string, int> beforeCounts, string afterSnapshot, string actedRef, WebActionType action)
    {
        var afterLines = afterSnapshot.Split('\n');
        var afterCounts = new Dictionary<string, int>();
        foreach (var line in afterLines.Select(StripRefs))
        {
            afterCounts[line] = afterCounts.GetValueOrDefault(line) + 1;
        }

        var refTag = $"[ref={actedRef}]";
        var actedLine = afterLines.FirstOrDefault(l => l.Contains(refTag));

        var removed = beforeCounts
            .SelectMany(kv =>
                Enumerable.Repeat(kv.Key, Math.Max(0, kv.Value - afterCounts.GetValueOrDefault(kv.Key))))
            .ToList();

        // How many surplus occurrences of each line count as added.
        var surplusBudget = afterCounts.ToDictionary(
            kv => kv.Key,
            kv => Math.Max(0, kv.Value - beforeCounts.GetValueOrDefault(kv.Key)));
        var added = new List<string>();
        foreach (var line in afterLines)
        {
            var stripped = StripRefs(line);
            if (surplusBudget.GetValueOrDefault(stripped) > 0)
            {
                added.Add(line);
                surplusBudget[stripped]--;
            }
        }

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"[{action} on {actedRef}]");
        if (actedLine is not null)
        {
            sb.AppendLine($"[after: {actedLine.TrimStart()}]");
        }

        if (removed.Count == 0 && added.Count == 0)
        {
            sb.AppendLine("[no visible changes]");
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

        return sb.ToString().TrimEnd();
    }
}