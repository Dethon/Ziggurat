using System.Text.Json;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure;

// A load that found its page open keeps the refs there, unless something has replaced the document since: the
// verdict stayed what it had been, and numbers of a page gone went on naming elements of the one in its place.
// The rest of an arrival is a real browser's to show (BackArrivalTests, PopupArrivalTests).
public class PageArrivalTests
{
    private static async Task<bool> RefsDieWhenAsync(Func<PageArrival, FakePage, Task> then)
    {
        var (context, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();
        var outcome = await manager.BrowseAsync("s1", "https://site.test/shop#lamps", context.Object, async tab =>
        {
            using var arrival = PageArrival.AtNewPage(tab, TimeSpan.FromSeconds(1));
            arrival.KeptItsDocument();
            await then(arrival, pages.Single());
            return arrival.Landing.RefsDied;
        });
        return outcome.ShouldBeOfType<TabOutcome<bool>.Ran>().Result;
    }

    [Fact]
    public async Task ALoadThatKeptItsDocument_KeepsItsRefs() =>
        (await RefsDieWhenAsync((_, _) => Task.CompletedTask)).ShouldBeFalse();

    [Fact]
    public async Task ALoadAnsweredAfterIt_PutsANewDocumentThere() =>
        (await RefsDieWhenAsync((arrival, _) =>
        {
            arrival.Answered(Mock.Of<IResponse>());
            return Task.CompletedTask;
        })).ShouldBeTrue();

    [Fact]
    public async Task ACheckThatCleared_LeftANewDocumentThere() =>
        (await RefsDieWhenAsync(async (arrival, page) =>
        {
            var stands = new Queue<BotWalls.Probe>(
                [Probe("Just a moment...", cloudflare: true), Probe("A shop", cloudflare: false)]);
            page.Mock.Setup(p => p.MainFrame.EvaluateAsync<JsonElement>(It.IsAny<string>(), It.IsAny<object?>()))
                .ReturnsAsync(() => JsonSerializer.SerializeToElement(stands.Dequeue(), JsonSerializerOptions.Web));

            (await arrival.PastTheWallAsync(CancellationToken.None)).ShouldBe((null, true));
        })).ShouldBeTrue();

    private static BotWalls.Probe Probe(string text, bool cloudflare) =>
        new("https://site.test/shop", text, text.Length, 200, [], [], [], cloudflare, []);
}