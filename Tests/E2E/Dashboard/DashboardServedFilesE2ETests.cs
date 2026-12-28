using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.Dashboard;

[Collection("DashboardE2E")]
[Trait("Category", "E2E")]
public sealed class DashboardServedFilesE2ETests(DashboardE2EFixture fixture)
{
    [SkippableFact]
    public async Task TheDashboardsFiles_AreCheckedAtEveryUse_AndGoOutCompressed_ThoseNamedAfterTheirContentKeptForGood()
    {
        Skip.If(string.IsNullOrEmpty(fixture.DashboardUrl), "Dashboard stack not available");
        var origin = new Uri(fixture.DashboardUrl);

        await ServedClientFiles.ShouldBeCheckedAtEveryUseAndCompressedAsync(
            origin, "service-worker.js", "service-worker-assets.js", "css/theme.css");
        await ServedClientFiles.ShouldBeKeptForGoodAsync(origin, "_framework/");

        var page = await fixture.CreatePageAsync();
        var opened = await page.GotoAsync(new Uri(origin, "/tokens").ToString());
        (await opened!.HeaderValueAsync("cache-control")).ShouldBe("no-cache");
    }
}