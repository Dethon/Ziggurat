using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure;

// The status a browse reports, and whether it asks again: of the document it settled on. A bot check's
// script can send the page on before the goto has a response to give, and the goto then answers none: the
// page alone says what the server answered, and a page now at another address than the one asked for moved
// itself there (in a loaded run the browse read Reddit's block page as a success with no status at all).
public class SettledDocumentTests
{
    private const string Asked = "https://example.test/thread";
    private const string Followed = "https://example.test/thread?solution=1";

    [Fact]
    public async Task AGotoThatAnsweredNoResponse_ReportsWhatThePageSaysItsServerAnswered()
    {
        var page = Page(Followed, navigationStatus: 403);

        (await PageArrival.SettledStatusAsync(page, response: null)).ShouldBe(403);
    }

    [Theory]
    [InlineData(200, Followed, 403, true)]
    [InlineData(null, Followed, 403, true)]
    [InlineData(null, Asked, 403, false)]
    [InlineData(403, Asked, 403, false)]
    [InlineData(200, Followed, 200, false)]
    public void APageThatMovedItselfOntoAnError_IsAskedForAgain(int? committed, string landed, int settled, bool again)
    {
        IResponse? response = committed is { } status ? Response(Asked, status) : null;

        PlaywrightWebBrowser.MovedItselfOntoAnError(
                Asked, response, new Landing(Asked, landed, Replaced: true) { HttpStatus = settled })
            .ShouldBe(again);
    }

    private static BoundedPage Page(string url, int? navigationStatus)
    {
        var page = new Mock<IPage>();
        page.SetupGet(p => p.Url).Returns(url);
        page.Setup(p => p.MainFrame.EvaluateAsync<int?>(It.IsAny<string>(), It.IsAny<object?>())).ReturnsAsync(navigationStatus);
        return new BoundedPage(page.Object, TimeProvider.System);
    }

    private static IResponse Response(string url, int status)
    {
        var response = new Mock<IResponse>();
        response.SetupGet(r => r.Url).Returns(url);
        response.SetupGet(r => r.Status).Returns(status);
        return response.Object;
    }
}