using System.Diagnostics;
using System.Net;
using Domain.Contracts;
using Domain.Judgments;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// A URL that answers with the picture itself: the browser renders its image-viewer document, and
// Camoufox's juggler never reports DOMContentLoaded for one — so the browse burned its whole
// 30-second wait on an event that cannot come and then answered "did not fully load" for a page
// that was nothing but the fully loaded picture. The committed response names its type; an image
// document waits for the image, not the event.
[Collection(PlaywrightCollections.IsolatedSessionsB)]
public class ImageDocumentBrowseTests(IsolatedSessionBrowserFixture fixture)
{
    // The picture is the test's own, off a server of its own: the claim is about the document the browser
    // makes of an image response, which a third party adds nothing to (it was Wikimedia's, live, and a bare
    // run then leaned on it being up and quick).
    [SkippableFact]
    public async Task ADirectImageUrl_AnswersSuccessWithoutWaitingOutTheClock()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var photo = File.ReadAllBytes(Path.Combine(E2E.Fixtures.TestHelpers.FindSolutionRoot(), "Tests", "E2E", "Sugary", "meal-photo.jpg"));
        var (port, server) = await TestPort.StartWebAsync(port =>
        {
            var host = WebApplication.CreateBuilder();
            host.WebHost.UseKestrel(options => options.Listen(IPAddress.Any, port));
            var built = host.Build();
            built.MapGet("/cat.jpg", () => Results.Bytes(photo, "image/jpeg"));
            return built;
        });
        await using var serving = server;
        var picture = $"http://host.docker.internal:{port}/cat.jpg";
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var sw = Stopwatch.StartNew();
            var nav = await fixture.Browser.NavigateAsync(new BrowseRequest(sessionId, picture) { Caller = JudgmentCaller.None });
            sw.Stop();

            nav.Status.ShouldBe(BrowseStatus.Success, nav.ErrorMessage);
            nav.ErrorMessage.ShouldBeNull();
            nav.ImageCount.ShouldBe(1);
            // Well under the 30s the dead wait used to cost.
            sw.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(20));

            // The entry's ref reaches the picture like any other page's would.
            var imageRef = System.Text.RegularExpressions.Regex.Match(nav.Content!, @"\[image (i-\d+):").Groups[1].Value;
            var fetched = await fixture.Browser.FetchImagesAsync(new ImageFetchRequest(sessionId, [imageRef]));
            fetched.Images.ShouldHaveSingleItem().Status.ShouldBe(ImageFetchStatus.Success);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }
}