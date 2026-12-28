using System.Net;
using Shouldly;

namespace Tests.E2E.Fixtures;

// How a client's published files are served, asked of its host as its image runs it.
public static class ServedClientFiles
{
    // Told nothing, a browser keeps a file for a tenth of its age: a deploy's new worker was given the list
    // of files of the deploy before, asked for files that were gone, and failed to install. Compressed as
    // they were published: the styles and scripts went out whole, four times the size.
    public static async Task ShouldBeCheckedAtEveryUseAndCompressedAsync(Uri origin, params string[] paths)
    {
        using var client = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.None });
        foreach (var path in paths)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, path));
            request.Headers.Add("Accept-Encoding", "gzip, deflate, br");
            using var response = await client.SendAsync(request);

            response.StatusCode.ShouldBe(HttpStatusCode.OK, path);
            response.Headers.CacheControl.ShouldNotBeNull(path).NoCache.ShouldBeTrue(path);
            response.Content.Headers.ContentEncoding.ShouldBe(["br"], path);
        }
    }

    // A file named after what it holds never changes under its name.
    public static async Task ShouldBeKeptForGoodAsync(Uri origin, string directory)
    {
        using var client = new HttpClient();
        var manifest = await client.GetStringAsync(new Uri(origin, "service-worker-assets.js"));
        var library = manifest.Split('"').First(part =>
            part.StartsWith(directory, StringComparison.Ordinal) && part.EndsWith(".wasm", StringComparison.Ordinal));
        using var response = await client.GetAsync(new Uri(origin, library));

        response.StatusCode.ShouldBe(HttpStatusCode.OK, library);
        response.Headers.CacheControl.ShouldNotBeNull(library).MaxAge.ShouldBe(TimeSpan.FromDays(365), library);
    }
}