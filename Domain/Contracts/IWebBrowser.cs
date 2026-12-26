using Domain.DTOs;
using Domain.Judgments;

namespace Domain.Contracts;

public interface IWebBrowser
{
    Task<BrowseResult> NavigateAsync(BrowseRequest request, CancellationToken ct = default);
    Task<SnapshotResult> SnapshotAsync(SnapshotRequest request, CancellationToken ct = default);
    Task<WebActionResult> ActionAsync(WebActionRequest request, CancellationToken ct = default);

    Task<ImageFetchResult> FetchImagesAsync(ImageFetchRequest request, CancellationToken ct = default);

    Task<ScreenshotResult> ScreenshotAsync(ScreenshotRequest request, CancellationToken ct = default);
}

// A picture of the current tab as a person would see it. Screen is which viewport-high slice of
// the page to show, counted from 1 at the top; null shows the page where it is scrolled now, which
// is where the last action left it.
public record ScreenshotRequest(string SessionId, int? Screen = null)
{
    // Each ref on screen drawn where its element is, by its number.
    public bool Marked { get; init; }
}

public enum ScreenshotStatus
{
    Success,
    SessionNotFound,

    // The current tab is gone under a live session. Url names the page to browse again.
    TabClosed,

    // The page stopped answering, so its tab was closed: browsing it again tends to hang the same way.
    Unresponsive,

    // The page is in the person's hands (web_handoff), and nothing reaches it until they give it back.
    WithThePerson,
    Error
}

public record ScreenshotResult(
    string SessionId,
    ScreenshotStatus Status,
    string? Url = null,
    string? Title = null,
    string? MediaType = null,
    byte[]? Bytes = null,
    string? ErrorMessage = null)
{
    // Which screen the picture shows and how many the page is tall, so the model can ask for the
    // next one or know there is none -- a past-the-end ask shows the last.
    public int Screen { get; init; }

    public int Screens { get; init; }

    // The picture's size, which is the viewport's: a point of it is a point a click can be sent to.
    public int Width { get; init; }

    public int Height { get; init; }

    // How many refs a marked picture carries; null where none were asked for.
    public int? Marks { get; init; }
}

public record ImageFetchRequest(string SessionId, IReadOnlyList<string> Refs);

// One picture asked for, and either its bytes or the wall it hit. Every failure names its own,
// because a model told only "unavailable" either retries a permanent failure or abandons a
// retryable one.
public record FetchedImage(
    string Ref,
    string? MediaType,
    byte[]? Bytes,
    ImageFetchStatus Status,
    // What the entry called it. Carried back because it is the name a note left in the picture's
    // place has to use -- the model chose this image by that label, not by its ref.
    string? Label = null,
    // For the two stale-ref walls: the address whose refs these were -- the page to browse again
    // (closed) or to refresh (superseded).
    string? Url = null);

public enum ImageFetchStatus
{
    Success,

    // The ref parses but names no image on this page -- an element ref, or one the size filter
    // never listed. Distinct from a dead session: the page is alive and simply does not have it.
    NotAnImageRef,

    // The site answered the fetch with a refusal or an error, through the very browser that was
    // just served the page.
    SiteRefused,

    // The picture's bytes never arrived at all -- the address on the page is a dead link, so the
    // browser has nothing to read and retrying is wasted work. Distinct from SiteRefused, which
    // is a picture the page displays but will not let script share.
    NeverLoaded,

    // The ref's tab is still open, but a later stamp renumbered its refs -- snapshot or browse
    // the page again for fresh ones.
    RefSuperseded,

    // The ref's tab is gone -- evicted at the cap. Url names the page to browse again.
    RefClosed,

    // The page stopped answering, so its tab was closed: browsing it again tends to hang the same way.
    Unresponsive,

    // The page is in the person's hands (web_handoff), and nothing reaches it until they give it back.
    WithThePerson
}

// The two other walls are not states of a fetch, because neither reaches one: a dead session is
// answered by ImageFetchResult.SessionMissing before any ref is looked up, and a ref past the
// per-call cap is named in the envelope rather than attempted. A status nothing can produce is a
// refusal nobody can receive.

public record ImageFetchResult(
    string SessionId,
    IReadOnlyList<FetchedImage> Images,
    bool SessionMissing = false);

public record StructuredData(
    string Type,
    string RawJson);

public record BrowseRequest(
    string SessionId,
    string Url,
    string? Selector = null,
    int MaxLength = 10000,
    int Offset = 0,
    bool UseReadability = false,
    bool ScrollToLoad = false,
    int ScrollSteps = 3)
{
    // The browsing turn — the model it was addressed to and who asked — from the tool call's
    // `_meta`. Handed to the modal judgment and nothing else: its client sends nothing for a turn
    // addressed to the local box, and bills the rest to whoever asked. Required, so a new browse
    // cannot be built without saying who is behind it; `JudgmentCaller.None` is a browse with no
    // turn (a fixture, a harness).
    public required JudgmentCaller Caller { get; init; }

    // The person whose own browser context the tab opens in, by the user id of the account the turn
    // acts for; null is the anonymous context, which carries nobody's cookies.
    public string? Person { get; init; }
}

public record BrowseResult(
    string SessionId,
    string Url,
    BrowseStatus Status,
    string? Title,
    string? Content,
    int ContentLength,
    bool Truncated,
    WebPageMetadata? Metadata,
    IReadOnlyList<StructuredData>? StructuredData,
    IReadOnlyList<ModalDismissed>? DismissedModals,
    string? ErrorMessage)
{
    // How many pictures the body lists, and how many only paging forward would reach.
    public int ImageCount { get; init; }

    public int ImagesBeyondWindow { get; init; }

    // What the server answered for the document on screen, when the browser saw one — the one the
    // page's own script moved it to, if it moved. A 404 arrives as an empty page like any other,
    // and without this a guessed url that does not exist reads as a page with nothing on it.
    public int? HttpStatus { get; init; }

    // Where the next window starts, when the body was cut. The cut backs up — to a newline, past
    // a partial image entry — and appends a suffix, so no arithmetic on the body's length finds
    // this position.
    public int? NextOffset { get; init; }

    // An anonymous browse of a site this session also has open as a person: what it shows is the
    // site's answer to nobody, and its sign-in page says nothing about that person's login.
    public bool SiteOpenAsPerson { get; init; }

    // A check against programs stands where the page should: what was read is the check.
    public BotWall? Wall { get; init; }

    public BrowseFailure? Failure { get; init; }

    // The file the address was, where it was one (NotAPage), kept or said not to be.
    public IReadOnlyList<PageDownload> Downloads { get; init; } = [];

    // What the page asked or said in a dialog while it loaded, and how each was answered.
    public IReadOnlyList<PageDialog> Dialogs { get; init; } = [];
}

public record WebPageMetadata(
    string? Description,
    string? Author,
    DateOnly? DatePublished,
    string? SiteName);

// What a site put where the page should be, to tell people from programs: whose it is, and what gets past it.
public record BotWall(string Vendor, BotWallKind Kind);

public enum BotWallKind
{
    // The browser's own script answers it. Never told: it is waited out, or turns out to want a person.
    Clearing,

    // One button and nothing to answer. A browse presses it and asks for its page again; what an action led to
    // is never asked for again, so there it is told.
    Button,

    // A captcha, a box to tick: a person's to answer.
    Person,

    // The site turned the browser away, and will again.
    Refused
}

// What stopped a browse before there was a page, by what its caller should do next.
public enum BrowseFailure
{
    // The site turned the browser away, and will again.
    Blocked,

    // No such domain.
    NoSuchSite,

    // Nothing answered, or the answer was cut off: the same browse may work later.
    Unreachable,

    // The browser will not open it: a certificate it does not trust.
    Insecure,

    // The address is a file the server hands over, not a page to read.
    NotAPage,

    // The page stopped answering, so its tab was closed: browsing it again tends to hang the same way.
    Unresponsive,

    // The page is in the person's hands (web_handoff), and nothing reaches it until they give it back.
    WithThePerson
}

public enum BrowseStatus
{
    Success,
    Partial,
    Error,
    SessionNotFound,

    // A browse as a person whose remembered logins the server cannot open — no key, or the wrong
    // one. Refused rather than browsed logged out, and not worth retrying.
    LoginsUnreadable
}

public record ModalDismissed(ModalType Type, string Selector, string? ButtonText);

// ForUrl: the page whose refs the caller wants, for a snapshot composed with a browse — without
// it the snapshot reads the session's current tab, which a parallel browse may have moved. Person
// is the context that browse opened in, since one url may be open both anonymously and as a person.
public record SnapshotRequest(
    string SessionId,
    string? Selector = null,
    string? ForUrl = null,
    string? Person = null)
{
    // Only the lines that say this (a name, a role, a state), each under the regions it sits in.
    public string? Find { get; init; }

    // Only the region around this ref: the form, dialog, table row or list it is in.
    public string? Near { get; init; }
}

// Why a snapshot was not taken, where the caller can do something about it. ErrorMessage says what happened.
public enum SnapshotRefusal
{
    InvalidSelector,
    RefGone,

    // Nothing has been browsed, or the browser has gone since.
    NoSession,

    // The tab, or the page addressed, is gone under a live session. Url names the page to browse again.
    TabClosed,

    // The page stopped answering, so its tab was closed: browsing it again tends to hang the same way.
    Unresponsive,

    // The page is in the person's hands (web_handoff), and nothing reaches it until they give it back.
    WithThePerson
}

public record SnapshotResult(
    string SessionId,
    string? Url,
    string? Snapshot,
    int RefCount,
    string? ErrorMessage)
{
    // How many elements a scoped snapshot's selector named, null for the whole page: an empty
    // scoped snapshot is either a selector that named nothing or elements holding only text.
    public int? SelectorMatches { get; init; }

    public SnapshotRefusal? Refusal { get; init; }

    public PageLook? Look { get; init; }
}

// Why the page is better seen than listed. Count is how many controls have no name.
public record PageLook(PageLookReason Reason, int Count = 0);

public enum PageLookReason
{
    // A gesture that should have changed something changed nothing a snapshot lists.
    NothingChanged,

    // Much of the screen is drawn: a map, a chart, a plan of seats.
    Drawn,

    // Controls told apart by nothing but how they look.
    Unnamed
}

public enum WebActionType
{
    Click, Type, Fill, Select, Press, Clear,
    Hover, Focus, Drag, Back,

    // On the page where no ref is given (Press too): a screen down or up, or to an end; with a ref, the
    // element brought into view, and the pane it is in turned where a direction is given.
    Scroll,

    // A click whose button stays down for Value's seconds, on an element or at a point: a "press and hold".
    Hold,

    // Until the page says Value, or stops changing where none is given. The page only.
    Wait,

    // Value names files of the conversation's own (/web), one a line, given to a file field or to the
    // chooser a click on the element opens.
    Upload
}

public record WebActionRequest(
    string SessionId,
    string? Ref = null,
    WebActionType Action = WebActionType.Click,
    string? Value = null,
    string? EndRef = null,
    bool Force = false)
{
    // Yes to the confirm or prompt this action raises (a prompt is given Value). Unset, the page's question
    // is cancelled and told: nobody has read it yet.
    public bool AcceptDialog { get; init; }

    // A click, a hover or a drag's start at a place on the screen rather than on an element: what a snapshot does not list
    // (a map, a drawing) has no ref.
    public PagePoint? Point { get; init; }

    // Where a drag ends, from the ref or from Point.
    public PagePoint? EndPoint { get; init; }

    // How long a Wait goes on for words that have not come.
    public TimeSpan WaitLimit { get; init; } = DefaultWaitLimit;

    public static readonly TimeSpan DefaultWaitLimit = TimeSpan.FromSeconds(15);
}

// What a page an action led to says, from its top: its own part (main) where it names one.
public record PageOpening(string? Title, string Text, bool Truncated)
{
    public const int MaxLength = 1500;
}

// A place in the viewport, in the pixels of its screenshot.
public record PagePoint(int X, int Y);

// A file a page handed over rather than showing: the name it suggests and the address it came from, then
// where in the conversation's files it was kept (the mount's own path), or why it was not.
public record PageDownload(string Filename, string Url)
{
    public string? Path { get; init; }

    public long? Bytes { get; init; }

    public string? NotKept { get; init; }
}

// A page's alert, confirm, prompt or beforeunload, by Playwright's name for it. Accepted is OK or Leave.
public record PageDialog(string Type, string Message, bool Accepted);

public enum WebActionStatus
{
    Success, Error, ElementNotFound, SessionNotFound, Timeout,

    // The call itself cannot be carried out as written: a key the keyboard does not have, a gesture that
    // needs a ref and has none.
    InvalidRequest,

    // The element is there and the page does not let it be used as it stands: disabled, or not shown.
    // Nothing changes by trying again.
    NotActionable,

    // The ref is the other namespace's — an i- ref names a picture, and only view_image looks at
    // those. Refused by name before any tab is touched, because routed to a page it could only
    // fail as "element not found", which invites the wrong recovery.
    NotAnElementRef,

    // The ref's tab is still open, but a later snapshot renumbered its refs.
    RefSuperseded,

    // The ref's tab is gone -- evicted at the cap. RefUrl names the page to browse again.
    RefClosed,

    // The same for a gesture that named no ref, on the tab last touched. Url names the page.
    TabClosed,

    // The page stopped answering, so its tab was closed: browsing it again tends to hang the same way.
    Unresponsive,

    // The page is in the person's hands (web_handoff), and nothing reaches it until they give it back.
    WithThePerson
}

public record WebActionResult(
    string SessionId,
    WebActionStatus Status,
    string? Url,
    bool NavigationOccurred,
    string? Snapshot,
    string? ErrorMessage,
    // For the two stale-ref walls: the address whose refs these were.
    string? RefUrl = null)
{
    // Only where the action led to another page: in place, the diff says what changed.
    public PageOpening? PageText { get; init; }

    // What the server answered for the page the action led to, when the browser could tell.
    public int? HttpStatus { get; init; }

    // A check against programs stands where the page the action led to should.
    public BotWall? Wall { get; init; }

    // What the page asked or said in a dialog since the last answer, and how each was answered.
    public IReadOnlyList<PageDialog> Dialogs { get; init; } = [];

    // Files the page handed over since the last answer, each kept in the conversation's files or said not to be.
    public IReadOnlyList<PageDownload> Downloads { get; init; } = [];

    // What the gesture did that neither the tree nor the page's words show: where a scroll left the page.
    public string? Note { get; init; }

    public PageLook? Look { get; init; }

    // What to do about this failure in particular, where the browser could tell; else the status's own advice.
    public string? Hint { get; init; }

    // The tab acted on is a person's own: an action names only a ref, so nothing in the call says so.
    public bool AsPerson { get; init; }
}