using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.WebChat;

[Collection(WebChatE2ECollections.SignIn)]
[Trait("Category", "E2E")]
public sealed class ServedFilesE2ETests(WebChatE2EFixture fixture)
{
    [SkippableFact]
    public async Task TheAppsFiles_AreCheckedAtEveryUse_AndGoOutCompressed_ThoseNamedAfterTheirContentKeptForGood()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var origin = new Uri(fixture.WebChatUrl);

        await ServedClientFiles.ShouldBeCheckedAtEveryUseAndCompressedAsync(
            origin, "service-worker.js", "service-worker-assets.js", "push-handler.js", "css/theme.css");
        await ServedClientFiles.ShouldBeKeptForGoodAsync(origin, "_framework/");

        // Any address of the app's is its page, a space's own included.
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        var opened = await page.GotoAsync(new Uri(origin, $"/{WebChatStack.Kitchen.Slug}").ToString());
        (await opened!.HeaderValueAsync("cache-control")).ShouldBe("no-cache");
        (await opened.HeaderValueAsync("content-type"))!.ShouldStartWith("text/html");
    }
}