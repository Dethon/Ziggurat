using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public class PlaywrightImageProbeTests
{
    // The browser had the picture and gives it to no script, and its server does not answer a second asking: the
    // pixels on the screen are still to be had, and one picture's silence is not the whole call's failure.
    [Fact]
    public async Task ASecondAskingTheServerNeverAnswers_GivesNothing_AndTheNextRungIsTried()
    {
        var page = new Mock<IPage>();
        page.Setup(p => p.Context.APIRequest.GetAsync("https://slow.test/map.png", It.IsAny<APIRequestContextOptions?>()))
            .ThrowsAsync(new TimeoutException("Timeout 10000ms exceeded."));

        (await new PlaywrightImageProbe(new BoundedPage(page.Object, TimeProvider.System))
            .ContextRequestAsync("https://slow.test/map.png")).ShouldBeNull();
    }
}