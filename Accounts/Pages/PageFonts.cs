using System.Reflection;

namespace Accounts.Pages;

// The chat's own type, built into this service from the chat client's files (Accounts.csproj) and served under its
// own path: the pages are opened on hosts that serve none of the chat's files, and signed out.
public static class PageFonts
{
    private const string Path = "/fonts";

    private static readonly Dictionary<string, byte[]> _files = Assembly.GetExecutingAssembly()
        .GetManifestResourceNames()
        .Where(name => name.EndsWith(".woff2", StringComparison.Ordinal))
        .ToDictionary(name => name, Read);

    public const string Faces =
        $$"""
        @font-face { font-family: Fraunces; src: url({{AccountsApp.PathBase}}{{Path}}/fraunces.woff2) format("woff2"); font-weight: 400 700; font-display: swap; }
        @font-face { font-family: "Hanken Grotesk"; src: url({{AccountsApp.PathBase}}{{Path}}/hanken-grotesk-400.woff2) format("woff2"); font-weight: 400; font-display: swap; }
        @font-face { font-family: "Hanken Grotesk"; src: url({{AccountsApp.PathBase}}{{Path}}/hanken-grotesk-600.woff2) format("woff2"); font-weight: 600; font-display: swap; }
        """;

    public static void Map(IEndpointRouteBuilder accounts) =>
        accounts.MapGet(Path + "/{name}", (string name, HttpContext http) =>
        {
            if (!_files.TryGetValue(name, out var font))
            {
                return Results.NotFound();
            }

            http.Response.Headers.CacheControl = "public, max-age=604800";
            return Results.Bytes(font, "font/woff2");
        });

    private static byte[] Read(string name)
    {
        using var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)!;
        using var bytes = new MemoryStream();
        resource.CopyTo(bytes);
        return bytes.ToArray();
    }
}