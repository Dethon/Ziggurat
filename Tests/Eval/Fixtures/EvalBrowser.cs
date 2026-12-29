using Domain.Tools.Web.Vfs;
using Infrastructure.Clients.Browser;
using Tests.Integration.Fixtures;

namespace Tests.Eval.Fixtures;

// One browser for a class of proofs, which had launched one a case. Each case serves the site itself, so what
// was submitted there is its own, and browses it in sessions no other case names.
public sealed class EvalBrowser : IAsyncLifetime
{
    private readonly string _files = Path.Combine(Path.GetTempPath(), $"eval-browser-{Guid.NewGuid():N}");

    public PlaywrightWebBrowser Browsing { get; private set; } = null!;
    public WebFileAreas Areas { get; private set; } = null!;

    public Task InitializeAsync()
    {
        Areas = new WebFileAreas(_files, 10_000_000);
        Browsing = new PlaywrightWebBrowser(
            browserFactory: async () => await EvalWeb.LaunchBrowserAsync(await TestPlaywright.DriverAsync()), files: Areas,
            gestureDeadline: CamoufoxBackend.Patience, frameDeadline: CamoufoxBackend.Patience);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await Browsing.DisposeAsync();
        if (Directory.Exists(_files))
        {
            Directory.Delete(_files, recursive: true);
        }
    }
}