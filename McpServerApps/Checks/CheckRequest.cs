using Domain.Apps;
using Domain.Contracts;

namespace McpServerApps.Checks;

public sealed record CheckViewport(int Width, int Height)
{
    public string Name => $"{Width}x{Height}";
    public string Screenshot => $"{Name}.png";
    public string ScreenshotAfter => $"{Name}-after.png";
}

// One file of the app's `checks/`.
public sealed record CheckAssertion(string File, string Source);

// Parallel: how many assertions run at once, each in a page of its own; null runs them in order in the viewport's page.
// CallToken: the asking call's, which the page reads and asks with. Household: the one it proved, for the asks' cap.
public sealed record CheckRequest(
    IReadOnlyList<CheckViewport> Viewports, string Path, AppManifest Manifest, IReadOnlyList<CheckAssertion> Assertions,
    string CallToken, ICallHousehold Household, string? Settings = null, int? Parallel = null)
{
    // The kinds of call the page is answered as by a household that does not answer (CheckRefusals).
    public IReadOnlyList<string> Refuse { get; init; } = [];
}

public abstract record CheckOutcome
{
    public sealed record Ran(CheckReport Report) : CheckOutcome;

    public sealed record Refused(string Limit, int Value) : CheckOutcome;

    // Deleted while its check waited for a slot.
    public sealed record Gone : CheckOutcome;
}