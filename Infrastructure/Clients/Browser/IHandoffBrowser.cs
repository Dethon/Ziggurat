namespace Infrastructure.Clients.Browser;

// The tab a person logs in on. It opens in that person's own browser context but outside every
// browse session's tab pool, so no ref, browse or action of the agent can reach it while the
// person is typing into it; the person reaches it through the live view alone, and what they
// leave behind in the context — cookies, storage — is what a later `asMe` browse inherits.
public interface IHandoffBrowser
{
    // Opens the url in a fresh handoff tab and answers its id.
    Task<string> OpenHandoffAsync(string person, string url, CancellationToken ct = default);

    // Puts the page the session has open at the url in the person's hands, as it stands: theirs in their own
    // context, or else the anonymous one. Until the handoff closes nothing the agent calls reaches it. Null
    // where the session has no such page to give.
    Task<HandedPage?> HandOverPageAsync(string sessionId, string person, string url, CancellationToken ct = default);

    // False once the tab is closed — by the handoff ending, or by the browser connection dying
    // underneath it.
    bool IsHandoffOpen(string handoffId);

    // Closes a login's tab; a page handed over goes back to its session, and where the person finished with it,
    // it is the page the agent's next call goes to.
    Task CloseHandoffAsync(string handoffId, bool finished = false);

    // Frames of the page on top of the handoff (the tab, or the newest popup it opened) until the
    // returned handle is disposed, and where its text fields are whenever that changes. One view at a
    // time: a newer stream of the same handoff ends the older, so a phone that reconnects is never
    // frozen by the socket it left behind.
    Task<IAsyncDisposable> StreamHandoffAsync(
        string handoffId, Func<HandoffFrame, Task> onFrame, Func<IReadOnlyList<HandoffField>, Task>? onFields = null,
        CancellationToken ct = default);

    // The person's input, dispatched to the page on top.
    Task SendHandoffInputAsync(string handoffId, HandoffInput input, CancellationToken ct = default);

    // Where the handoff's open pages are now: the person goes on from the address it was opened at.
    IReadOnlyList<string> HandoffUrls(string handoffId);

    // Every host a page of the handoff landed on: the sites a login there may have touched.
    IReadOnlyList<string> HandoffVisitedHosts(string handoffId);
}

// AsPerson: the page is open in the person's own context, not the one everybody browses in.
public record HandedPage(string HandoffId, bool AsPerson);

public record HandoffFrame(byte[] Jpeg, int ViewportWidth, int ViewportHeight);

// A text field of the page on top, as fractions of the frame, and the kind of keyboard it wants
// (text, email, tel, number, url, password, one-time-code). Where it is and what kind — never what it holds.
public record HandoffField(double X, double Y, double Width, double Height, string Kind, bool Focused);

// Positions are fractions of the frame (0..1), so the view needs no idea of the page's size.
public abstract record HandoffInput
{
    public sealed record MouseMove(double X, double Y) : HandoffInput;

    public sealed record MouseDown(double X, double Y, string Button = "left") : HandoffInput;

    public sealed record MouseUp(double X, double Y, string Button = "left") : HandoffInput;

    public sealed record Wheel(double DeltaX, double DeltaY) : HandoffInput;

    // A DOM `key` name: "a", "Enter", "Backspace", "Shift".
    public sealed record KeyDown(string Key) : HandoffInput;

    public sealed record KeyUp(string Key) : HandoffInput;

    // Text as a phone keyboard or a paste delivers it, inserted whole.
    public sealed record Text(string Value) : HandoffInput;

    // The size the view shows the page at, in CSS pixels: the tab is drawn at that size, so a phone
    // sees the site's own phone layout rather than a desktop page shrunk to a strip.
    public sealed record Resize(int Width, int Height) : HandoffInput;
}