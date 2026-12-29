using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

public class AccessibilitySnapshotService(TimeSpan? frameDeadline = null)
{
    // What a filled password field reads as, in every snapshot and every action's diff. Fixed,
    // so it says nothing of the length either.
    public const string MaskedPassword = "(password hidden)";

    // What a filled field of a code reads as: a one-time code, or a card's security code.
    public const string MaskedCode = "(code hidden)";

    // A person handed a payment page leaves their card on it.
    public const string MaskedCard = "(card number hidden)";

    // The page's tree, each frame's own document listed under the frame that shows it: one numbering across
    // all of them, since a ref says nothing of which document it is in.
    public async Task<SnapshotCaptureResult> CaptureAsync(
        BoundedPage page, string? selectorScope = null, bool preserveRefs = false,
        int startNumber = 1, bool augmentRefs = false, string? near = null)
    {
        var budget = new FrameBudget(_framesDeadline);
        if (near is null)
        {
            return await CaptureFrameAsync(
                page.Main, new Scope(selectorScope, null), holdsFocus: true, preserveRefs, startNumber, augmentRefs, depth: 0, budget);
        }

        // The region is in the document its ref is in, and is read there.
        var target = await FindRefAsync(page, near);
        var holdsFocus = await HoldsFocusAsync(target.Frame);
        try
        {
            return await CaptureFrameAsync(
                target.Frame, new Scope(null, target.Selector), holdsFocus, preserveRefs, startNumber, augmentRefs, depth: 0, budget);
        }
        catch (TimeoutException)
        {
            // Read as a page is, a frame draws numbers without a limit, and one given up on may write them yet:
            // nothing could be numbered after them, so its page goes.
            throw new PageUnresponsiveException(page.Url);
        }
    }

    // Whether the keyboard is in this document, asked of each document around it.
    private static async Task<bool> HoldsFocusAsync(BoundedFrame frame)
    {
        for (var inner = frame; inner.Parent is { } around; inner = around)
        {
            if (!await (await inner.OwnerAsync()).EvaluateAsync<bool>("el => el.getRootNode().activeElement === el"))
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

    // How many frames one capture reads, and how deep: a page of embeds is not read frame by frame for ever.
    private const int MaxFrames = 8;
    private const int MaxFrameDepth = 3;

    // A frame that does not answer is listed without its contents; the page it sits in is still read.
    private static readonly TimeSpan _defaultFrameDeadline = TimeSpan.FromSeconds(3);
    private readonly TimeSpan _frameDeadline = frameDeadline ?? _defaultFrameDeadline;

    // The most numbers one frame draws. A frame's script that was not waited for may still run, and write
    // them, after the capture has gone on: its whole block is counted as drawn then, so no number it writes
    // late is ever handed to another element.
    internal const int MaxFrameRefs = 500;

    private const string FrameCutNote = "only this frame's first controls are numbered";

    // All of a capture's frames together: an action captures twice, and a page of frames that each take
    // their three seconds would hold it most of a minute.
    // Two frames' worth at least, where a frame is given longer.
    private readonly TimeSpan _framesDeadline =
        2 * (frameDeadline > _defaultFrameDeadline ? frameDeadline.Value : _defaultFrameDeadline);

    private sealed class FrameBudget(TimeSpan deadline)
    {
        private readonly long _began = Stopwatch.GetTimestamp();

        // Names this capture's frame marks: one an earlier capture left on the page is not this one's, and no
        // page knows the token to write a mark of its own.
        public string Token { get; } = Guid.NewGuid().ToString("N")[..12];

        public int Read { get; set; }

        public bool Spent => Read >= MaxFrames || Stopwatch.GetElapsedTime(_began) >= deadline;
    }

    private async Task<SnapshotCaptureResult> CaptureFrameAsync(
        BoundedFrame frame, Scope scope, bool holdsFocus, bool preserveRefs, int startNumber, bool augmentRefs, int depth,
        FrameBudget budget)
    {
        // The document a capture begins in is given what the page is, and a frame in it less, for its script
        // alone: what it stamped is counted once it has answered, and a script given up on is counted as its
        // whole block.
        DocumentRead read;
        try
        {
            read = JsonSerializer.Deserialize<DocumentRead>(
                await frame.EvaluateAsync<string>(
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
                    },
                    within: depth == 0 ? BoundedPage.Deadline : _frameDeadline),
                JsonSerializerOptions.Web)!;
        }
        catch (TimeoutException) when (depth > 0)
        {
            return new SnapshotCaptureResult(PageSnapshot.Empty, preserveRefs ? 0 : MaxFrameRefs) { GivenUp = true };
        }

        var stamped = read.Stamped;
        var documents = new Dictionary<int, PageSnapshot>();
        var unread = new HashSet<int>();
        foreach (var (slot, at) in read.Frames.Index())
        {
            if (depth >= MaxFrameDepth || budget.Spent)
            {
                unread.Add(at);
                continue;
            }

            budget.Read++;
            var asked = CaptureChildAsync(
                frame, slot, slot == read.FocusedFrame, preserveRefs, startNumber + stamped, augmentRefs, depth + 1, budget);
            var inner = await asked.IfBetweenDocumentsAsync(null);
            if (inner is { GivenUp: true } || asked.Exception?.InnerException is TimeoutException)
            {
                unread.Add(at);
            }

            if (inner is null)
            {
                continue;
            }

            // Counted whatever it lists: a frame given up on lists nothing and may yet write its block.
            stamped += inner.Stamped;
            documents[at] = inner.Snapshot;
        }

        var snapshot = new PageSnapshot(
            [.. read.Nodes.Select((node, at) => unread.Contains(at) ? node with { Unread = true } : node)]).WithFrames(documents);
        return new SnapshotCaptureResult(
            read.Cut ? new([.. snapshot.Nodes, SnapshotNode.Note(0, FrameCutNote)]) : snapshot, stamped, read.Matched)
        {
            Refusal = read.Refusal
        };
    }

    // What the script answers of one document. Frames is where in Nodes each frame marked with a slot stands, in
    // the order of the slots.
    private sealed record DocumentRead(IReadOnlyList<SnapshotNode> Nodes, IReadOnlyList<int> Frames, int Stamped)
    {
        public int? FocusedFrame { get; init; }

        public int? Matched { get; init; }

        // Whether it has more to number than the script was let.
        public bool Cut { get; init; }

        [JsonConverter(typeof(JsonStringEnumConverter<SnapshotRefusal>))]
        public SnapshotRefusal? Refusal { get; init; }
    }

    private async Task<SnapshotCaptureResult?> CaptureChildAsync(
        BoundedFrame parent, int slot, bool holdsFocus, bool preserveRefs, int startNumber, bool augmentRefs, int depth,
        FrameBudget budget) =>
        await parent.FrameAtAsync(
            $"[{AccessibilitySnapshotScripts.FrameSlotAttribute}='{budget.Token}:{slot}']", _frameDeadline) is { } child
            ? await CaptureFrameAsync(
                child, Scope.Whole, holdsFocus, preserveRefs, startNumber, augmentRefs, depth, budget)
            : null;

    private const string VisibleTextScript = $$"""
        () => {
            {{RefScripts.Deep}}
            {{RefScripts.ShownWords}}
            return shownWords();
        }
        """;

    // The page's own words, and those of the frame acted in when it is another: every frame's would tell an
    // advert's rotation as a change.
    public static async Task<string> VisibleTextAsync(BoundedPage page, BoundedFrame actedIn)
    {
        var text = await page.EvaluateAsync<string>(VisibleTextScript);
        return actedIn.IsMain
            ? text
            : text + "\n" + await actedIn.EvaluateAsync<string>(VisibleTextScript).IfBetweenDocumentsAsync("");
    }

    // The element a ref names and the document it is in: the page's own first, then each frame's.
    public static async Task<RefTarget> FindRefAsync(BoundedPage page, string @ref)
    {
        var main = new RefTarget(page.Main, $"[data-ref='{@ref}']");
        if (page.Frames is not { Count: > 0 } frames || await page.Main.HoldsAsync(main.Selector))
        {
            return main;
        }

        // All at once: one with no answer to give holds up only a ref that is in none of the others.
        await foreach (var asked in Task.WhenEach(frames.Select(holderAsync)))
        {
            if (await asked is { } holder)
            {
                return main with { Frame = holder };
            }
        }

        // Nowhere: the page's own locator says so when it is waited on.
        return main;

        async Task<BoundedFrame?> holderAsync(BoundedFrame frame) =>
            await frame.HoldsAsync(main.Selector).IfBetweenDocumentsAsync(false) ? frame : null;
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

    public sealed record RefTarget(BoundedFrame Frame, string Selector)
    {
        public ILocator Locator => Frame.Locator(Selector);
    }

    // Stamped is how many numbers this pass drew, which is what the lease commits. Matched is how many elements the
    // selector scope named; null when there was no scope.
    public record SnapshotCaptureResult(PageSnapshot Snapshot, int Stamped, int? Matched = null)
    {
        public SnapshotRefusal? Refusal { get; init; }

        // A frame that did not answer in time: it lists nothing because of that, and not for having nothing.
        public bool GivenUp { get; init; }
    }
}