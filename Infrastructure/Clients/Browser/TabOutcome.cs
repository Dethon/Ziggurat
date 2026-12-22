namespace Infrastructure.Clients.Browser;

// The work's result, or one arm per way the tab protocol refuses, so a caller maps every refusal in one switch.
public abstract record TabOutcome<T>
{
    // PopupAnswered: the answer came from a popup the action opened, not the acting tab.
    public sealed record Ran(T Result, bool PopupAnswered = false) : TabOutcome<T>;

    public sealed record NoSession : TabOutcome<T>;

    // The ref's tab is open; a later stamp renumbered its refs. Url is the address they were stamped on;
    // CurrentUrl, set only when a click moved the tab off it, makes the way back the browser's back.
    public sealed record Superseded(string Url, string? CurrentUrl = null) : TabOutcome<T>;

    // The tab is gone — evicted, or closed by the site. Url names the page to browse again.
    public sealed record Closed(string Url) : TabOutcome<T>;

    // The ref's range aged out and no current tab remains to answer the ordinary not-found.
    public sealed record Unknown : TabOutcome<T>;

    // The session replaced tabs faster than the acquisition could hold one: retryable.
    public sealed record AcquireExhausted : TabOutcome<T>;

    // The tab addressed by URL (the composed-snapshot exception) is no longer in the session.
    public sealed record AddressedTabGone(string Url) : TabOutcome<T>;

    // The person was handed this page and has not given it back.
    public sealed record WithThePerson(string Url) : TabOutcome<T>;

    // The work outran the deadline, so its tab was closed. Url is the page that hung.
    public sealed record Unresponsive(string Url) : TabOutcome<T>;
}

// How an action answers when its click opened a popup: the popup's stamping policy and the work reading it.
public sealed record PopupAnswer<T>(StampPolicy Stamping, Func<TabWorkContext, Task<T>> Answer);