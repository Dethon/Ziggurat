using Domain.DTOs.WebChat;
using JetBrains.Annotations;
using WebChat;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddUserSecrets<Program>(optional: true);

if (!builder.Environment.IsProduction())
{
    builder.WebHost.UseStaticWebAssets();
}

var app = builder.Build();

// The household's spaces are the hub's to say, never this host's, which reads no header and knows
// nobody: the page that learned its space names it here (manifestHelper), and what it names is held
// to the shapes a space's configuration takes. A page with nothing to name gets the default space's.
app.MapGet("/manifest.webmanifest", (string? slug, string? name, string? color, string? mark) =>
{
    // Longer than any space's name a person would install under; a longer one is no name here.
    const int maxName = 100;
    var spaceSlug = SpaceConfig.IsValidSlug(slug) ? slug! : SpaceConfig.DefaultSlug;
    var accent = SpaceConfig.IsValidHexColor(color) ? color : null;
    // Before the page has heard from the hub it knows its slug alone: the app is still that space's
    // (its start, id and scope), under the deployment's name until the page names it.
    var named = name is { Length: > 0 and <= maxName }
        ? new SpaceConfig(spaceSlug, name, accent ?? SpaceConfig.DefaultAccentColor)
        : null;
    var startUrl = spaceSlug == SpaceConfig.DefaultSlug ? "/" : $"/{spaceSlug}";
    var (manifestName, shortName) = WebManifestNaming.Resolve(named);
    // The bar the icon sits on (an installed window's title bar): a shade of the space's colour, on
    // which the mark drawn in that colour can be seen.
    var themeColor = accent is null ? "#1a1a2e" : SpaceIcon.BarColor(accent);

    // The mark is the device's own choice, which only its page knows (index.html's spaceMark).
    var icon = SpaceIcon.Url(accent ?? SpaceConfig.DefaultAccentColor, SpaceIcon.MarkOf(mark));
    var manifest = new
    {
        name = manifestName,
        short_name = shortName,
        start_url = startUrl,
        id = startUrl,
        scope = startUrl,
        display = "standalone",
        background_color = "#1a1a2e",
        theme_color = themeColor,
        prefer_related_applications = false,
        icons = new[] { new { src = icon, sizes = "any", type = "image/svg+xml" } }
    };

    return Results.Json(manifest, contentType: "application/manifest+json");
});

// A space's icon, drawn in its colour (SpaceIcon, which the apps server draws a built app's with too),
// and the one a browser tab shows.
app.MapGet(SpaceIcon.Path, (string? color, string? mark) =>
    Results.Text(SpaceIcon.Svg(color, SpaceIcon.MarkOf(mark)), "image/svg+xml"));
app.MapGet(SpaceIcon.TabPath, (string? color, string? mark) =>
    Results.Text(SpaceIcon.Tab(color, SpaceIcon.MarkOf(mark)), "image/svg+xml"));

// The client's files as they were published: compressed, those named after what they hold kept for good, and
// every other checked at each use. Without a word on that a browser keeps one for a tenth of its age, and a
// deploy's new service worker was handed the file list of the deploy before.
app.MapStaticAssets();

// Who is signed in is the accounts service's to say, never this configuration's.
app.MapGet("/api/config", (IConfiguration config) => new AppConfig(
    config["AgentUrl"] ?? throw new InvalidOperationException("AgentUrl is not configured"),
    config["WebPush:PublicKey"]));

app.MapFallbackToFile("index.html", new StaticFileOptions
{
    OnPrepareResponse = served => served.Context.Response.Headers.CacheControl = "no-cache"
});

await app.RunAsync();

namespace WebChat
{

    [UsedImplicitly]
    internal record AppConfig(string AgentUrl, string? VapidPublicKey);
}