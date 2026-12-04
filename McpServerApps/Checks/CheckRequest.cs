using Domain.Apps;
using Domain.Contracts;

namespace McpServerApps.Checks;

public sealed record CheckViewport(int Width, int Height)
{
    public string Name => $"{Width}x{Height}";
    public string Screenshot => $"{Name}.png";
    public string ScreenshotAfter => $"{Name}-after.png";
}

// One assertion file of the app's `checks/`, by its path in the app, and its text.
public sealed record CheckAssertion(string File, string Source);

// CallToken is the asking call's, which the page reads and asks with; Household is the one it proved, which
// the asks' cap is read on.
public sealed record CheckRequest(
    IReadOnlyList<CheckViewport> Viewports, string Path, AppManifest Manifest, IReadOnlyList<CheckAssertion> Assertions,
    string CallToken, ICallHousehold Household, string? Settings = null);

public abstract record CheckOutcome
{
    public sealed record Ran(CheckReport Report) : CheckOutcome;

    public sealed record Refused(string Limit, int Value) : CheckOutcome;
}