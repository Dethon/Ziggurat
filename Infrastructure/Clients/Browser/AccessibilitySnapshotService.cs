using System.Diagnostics;
using System.Text.Json;
using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

public partial class AccessibilitySnapshotService(TimeSpan? frameDeadline = null, TimeProvider? clock = null)
{
    // What a filled password field reads as, in every snapshot and every action's diff. Fixed,
    // so it says nothing of the length either.
    public const string MaskedPassword = "(password hidden)";

    // What a filled field of a code reads as: a one-time code, or a card's security code.
    public const string MaskedCode = "(code hidden)";

    // A person handed a payment page leaves their card on it.
    public const string MaskedCard = "(card number hidden)";

    // The ref of an element not numbered yet, in a look that numbers nothing.
    internal const string Unnumbered = "e-0";

    // The page's tree, each frame's own document listed under the frame that shows it: one numbering across
    // all of them, since a ref says nothing of which document it is in.
    public async Task<SnapshotCaptureResult> CaptureAsync(
        IPage page, string? selectorScope, string sessionId, bool preserveRefs = false,
        int startNumber = 1, bool augmentRefs = false, string? near = null)
    {
        var budget = new FrameBudget();
        var whole = new Document(
            (script, args) => PageReads.EvaluateAsync<JsonElement>(page, script, args, _time), selector => page.Locator(selector));
        if (near is null)
        {
            return await CaptureFrameAsync(
                whole, new Scope(selectorScope, null), holdsFocus: true, preserveRefs, startNumber, augmentRefs, depth: 0, budget);
        }

        // The region is in the document its ref is in, and is read there.
        var target = await PageReads.AnsweredAsync(page, FindRefAsync(page, near), _time);
        var holder = ReferenceEquals(target.Frame, page.MainFrame)
            ? whole
            : new Document(
                (script, args) => PageReads.AnsweredAsync(page, target.Frame.EvaluateAsync<JsonElement>(script, args), _time),
                selector => target.Frame.Locator(selector));
        return await CaptureFrameAsync(
            holder, new Scope(null, target.Selector), await PageReads.AnsweredAsync(page, HoldsFocusAsync(target.Frame), _time),
            preserveRefs, startNumber, augmentRefs, depth: 0, budget);
    }

    // Whether the keyboard is in this document, asked of each document around it.
    private static async Task<bool> HoldsFocusAsync(IFrame frame)
    {
        for (var inner = frame; inner.ParentFrame is not null; inner = inner.ParentFrame)
        {
            var element = await inner.FrameElementAsync();
            if (!await element.EvaluateAsync<bool>("el => el.getRootNode().activeElement === el"))
            {
                return false;
            }
        }

        return true;
    }

    // What of a document is read: all of it, what a selector names, or the region around one element.
    private sealed record Scope(string? Selector, string? Near)
    {
        public static readonly Scope Whole = new(null, null);
    }

    // One document of the page, its own or a frame's, by the two things a capture asks of it.
    private sealed record Document(
        Func<string, object?, Task<JsonElement>> EvaluateAsync, Func<string, ILocator> Locate);

    // How many frames one capture reads, and how deep: a page of embeds is not read frame by frame for ever.
    private const int MaxFrames = 8;
    private const int MaxFrameDepth = 3;

    // A frame that does not answer is listed without its contents; the page it sits in is still read.
    private static readonly TimeSpan _defaultFrameDeadline = TimeSpan.FromSeconds(3);
    private readonly TimeProvider _time = clock ?? TimeProvider.System;
    private readonly TimeSpan _frameDeadline = frameDeadline ?? _defaultFrameDeadline;

    // The most numbers one frame draws. A frame's script that was not waited for may still run, and write
    // them, after the capture has gone on: its whole block is counted as drawn then, so no number it writes
    // late is ever handed to another element.
    internal const int MaxFrameRefs = 500;

    private const string FrameCutNote = "- note: only this frame's first controls are numbered";

    // All of a capture's frames together: an action captures twice, and a page of frames that each take
    // their three seconds would hold it most of a minute.
    private static readonly TimeSpan _framesDeadline = TimeSpan.FromSeconds(6);

    private sealed class FrameBudget
    {
        private readonly long _began = Stopwatch.GetTimestamp();

        // Names this capture's frame marks, on the page and in the listing: a mark an earlier capture left
        // on the page is not this one's, and no page knows the token to write a mark of its own.
        public string Token { get; } = Guid.NewGuid().ToString("N")[..12];

        public int Read { get; set; }

        public bool Spent => Read >= MaxFrames || Stopwatch.GetElapsedTime(_began) >= _framesDeadline;
    }

    private async Task<SnapshotCaptureResult> CaptureFrameAsync(
        Document frame, Scope scope, bool holdsFocus, bool preserveRefs, int startNumber, bool augmentRefs, int depth,
        FrameBudget budget)
    {
        // The document a capture begins in is bounded as any read of the page is, and a frame shorter, by its
        // script alone: what it stamped is counted once it has answered,
        // and a script given up on is counted as its whole block.
        var evaluating = frame.EvaluateAsync(
            AccessibilitySnapshotScripts.Snapshot,
            new
            {
                scope = scope.Selector,
                near = scope.Near,
                holdsFocus,
                preserveRefs,
                augmentRefs,
                startNumber,
                slotToken = budget.Token,
                maxStamps = depth == 0 ? (int?)null : MaxFrameRefs
            });
        JsonElement result;
        try
        {
            result = depth == 0 ? await evaluating : await evaluating.WaitAsync(_frameDeadline);
        }
        catch (TimeoutException)
        {
            // Given up on, not stopped: whatever it ends in is nobody's to hear.
            _ = evaluating.ContinueWith(
                left => left.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return new SnapshotCaptureResult("", 0, preserveRefs ? 0 : MaxFrameRefs, null);
        }

        var refCount = result.GetProperty("refCount").GetInt32();
        var stamped = result.GetProperty("stamped").GetInt32();
        int? matched = result.TryGetProperty("matched", out var m) ? m.GetInt32() : null;
        var refusal = result.TryGetProperty("invalidSelector", out _) ? SnapshotRefusal.InvalidSelector
            : result.TryGetProperty("nearMissing", out _) ? SnapshotRefusal.RefGone
            : (SnapshotRefusal?)null;

        var focusedSlot = result.TryGetProperty("focusedSlot", out var held) && held.ValueKind == JsonValueKind.Number
            ? held.GetRawText()
            : null;

        var lines = new List<string>();
        foreach (var line in (result.GetProperty("snapshot").GetString() ?? "").Split('\n'))
        {
            if (FrameSlotOf(line, budget.Token) is not { } slot)
            {
                lines.Add(line);
                continue;
            }

            lines.Add(line[..slot.Index]);
            if (depth >= MaxFrameDepth || budget.Spent)
            {
                continue;
            }

            budget.Read++;
            var inner = await CaptureChildAsync(
                frame, slot.Number, slot.Number == focusedSlot, preserveRefs, startNumber + stamped, augmentRefs, depth + 1, budget);
            if (inner is null)
            {
                continue;
            }

            // Counted whatever it lists: a frame given up on lists nothing and may yet write its block.
            stamped += inner.Stamped;
            refCount += inner.RefCount;
            if (inner.Snapshot.Length > 0)
            {
                var indent = new string(' ', line.Length - line.TrimStart().Length + 2);
                lines.AddRange(inner.Snapshot.Split('\n').Select(innerLine => indent + innerLine));
            }
        }

        if (result.TryGetProperty("cut", out var cut) && cut.ValueKind == JsonValueKind.True)
        {
            lines.Add(FrameCutNote);
        }

        return new SnapshotCaptureResult(string.Join('\n', lines), refCount, stamped, matched) { Refusal = refusal };
    }

    private async Task<SnapshotCaptureResult?> CaptureChildAsync(
        Document parent, string slot, bool holdsFocus, bool preserveRefs, int startNumber, bool augmentRefs, int depth,
        FrameBudget budget)
    {
        try
        {
            var element = await parent.Locate($"[{AccessibilitySnapshotScripts.FrameSlotAttribute}='{budget.Token}:{slot}']")
                .ElementHandleAsync(new() { Timeout = (float)_frameDeadline.TotalMilliseconds });
            if (await element.ContentFrameAsync() is not { } child)
            {
                return null;
            }

            return await CaptureFrameAsync(
                new Document(child.EvaluateAsync<JsonElement>, selector => child.Locator(selector)),
                Scope.Whole, holdsFocus, preserveRefs, startNumber, augmentRefs, depth, budget);
        }
        catch (Exception ex) when (ex is TimeoutException
                                   || (ex is PlaywrightException && !BrowserSessionManager.IsConnectionClosed(ex)))
        {
            return null;
        }
    }

    private static (int Index, string Number)? FrameSlotOf(string line, string token)
    {
        var open = $" {AccessibilitySnapshotScripts.FrameSlotOpen}{token}:";
        if (!line.EndsWith(AccessibilitySnapshotScripts.FrameSlotClose, StringComparison.Ordinal)
            || line.LastIndexOf(open, StringComparison.Ordinal) is not (>= 0 and var at))
        {
            return null;
        }

        var number = line[(at + open.Length)..^AccessibilitySnapshotScripts.FrameSlotClose.Length];
        return number.Length > 0 && number.All(char.IsAsciiDigit) ? (at, number) : null;
    }

    // What a person could read on the page, a line a block: innerText leaves out what is not rendered.
    private const string VisibleTextScript = "() => document.body ? document.body.innerText : ''";

    // The page's own words, and those of the frame acted in when it is another: every frame's would tell an
    // advert's rotation as a change.
    public async Task<string> VisibleTextAsync(IPage page, IFrame? actedIn = null)
    {
        var text = await PageReads.EvaluateAsync<string>(page, VisibleTextScript, null, _time);
        if (actedIn is null || ReferenceEquals(actedIn, page.MainFrame))
        {
            return text;
        }

        try
        {
            return text + "\n" + await PageReads.AnsweredAsync(page, actedIn.EvaluateAsync<string>(VisibleTextScript), _time);
        }
        catch (PlaywrightException ex) when (!BrowserSessionManager.IsConnectionClosed(ex))
        {
            return text;
        }
    }

    // The element a ref names and the document it is in: the page's own first, then each frame's.
    public static async Task<RefTarget> FindRefAsync(IPage page, string @ref)
    {
        var selector = $"[data-ref='{@ref}']";
        var main = new RefTarget(page.MainFrame, page.Locator(selector), selector);
        if (page.Frames.Count == 1 || await main.Locator.CountAsync() > 0)
        {
            return main;
        }

        foreach (var frame in page.Frames.Where(frame => !ReferenceEquals(frame, page.MainFrame) && !frame.IsDetached))
        {
            try
            {
                if (await frame.Locator(selector).CountAsync() > 0)
                {
                    return new RefTarget(frame, frame.Locator(selector), selector);
                }
            }
            catch (PlaywrightException ex) when (!BrowserSessionManager.IsConnectionClosed(ex))
            {
                // A frame between two documents holds no ref.
            }
        }

        // Nowhere: the page's own locator says so when it is waited on.
        return main;
    }

    // Whether the element a ref names came to stand for another item since it was last listed.
    public static Task<bool> IsReusedAsync(RefTarget target, string @ref) =>
        target.Frame.EvaluateAsync<bool>(ReusedScript, @ref);

    private const string ReusedScript = $$"""
        ref => {
            {{RefScripts.Deep}}
            {{RefScripts.Reuse}}
            return reusedRefs().has(ref);
        }
        """;

    public sealed record RefTarget(IFrame Frame, ILocator Locator, string Selector);

    // RefCount is every ref the snapshot lists, Stamped those this pass numbered: the lease commits the second.
    // Matched is how many elements the selector scope named; null when there was no scope.
    public record SnapshotCaptureResult(string Snapshot, int RefCount, int Stamped, int? Matched = null)
    {
        public SnapshotRefusal? Refusal { get; init; }
    }
}