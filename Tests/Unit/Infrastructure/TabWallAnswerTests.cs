using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.Judgments;
using Domain.Tools;
using Domain.Tools.Web;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure;

// What each tool answers when it meets a wall of the tab protocol. The code decides whether the same call is
// worth making again: a page that hung and a tab that is gone were internal_error to most of them, which is.
public class TabWallAnswerTests
{
    private const string Url = "https://a.test/";

    [Theory]
    [InlineData("web_browse")]
    [InlineData("web_snapshot")]
    [InlineData("web_action")]
    [InlineData("web_screenshot")]
    public async Task APageThatStoppedResponding_IsNotWorthTheSameCallAgain(string tool)
    {
        await using var browser = await BrowserOnAPageAsync(page =>
        {
            page.Setup(p => p.ContentAsync()).ThrowsAsync(new PageUnresponsiveException(Url));
            page.Setup(p => p.GoBackAsync(It.IsAny<PageGoBackOptions?>())).ThrowsAsync(new PageUnresponsiveException(Url));
            page.Setup(p => p.MainFrame.EvaluateAsync<It.IsAnyType>(It.IsAny<string>(), It.IsAny<object?>()))
                .Throws(new PageUnresponsiveException(Url));
        });

        var answer = await CallAsync(tool, browser);

        Code(answer).ShouldBe(ToolError.Codes.UnsupportedOperation, answer.ToJsonString());
        answer["retryable"]!.GetValue<bool>().ShouldBeFalse();
        answer["message"]!.GetValue<string>().ShouldContain("stopped responding");
        answer["hint"]!.GetValue<string>().ShouldContain("another source");
    }

    // A page whose script holds its thread refuses nothing: every question put to it simply goes unanswered.
    [Theory]
    [InlineData("web_browse")]
    [InlineData("web_snapshot")]
    [InlineData("web_action")]
    [InlineData("web_screenshot")]
    public async Task APageThatNeverAnswersAQuestion_IsUnresponsive_OnceTheReadsBoundIsSpent(string tool)
    {
        var clock = new ArmedClock();
        await using var browser = await BrowserOnAPageAsync(page =>
        {
            page.Setup(p => p.ContentAsync()).ReturnsAsync("<html><body>Read before it hung</body></html>");
            page.Setup(p => p.MainFrame.EvaluateAsync<It.IsAnyType>(It.IsAny<string>(), It.IsAny<object?>()))
                .Returns(new InvocationFunc(NeverAnswered));
        }, clock);

        // Those the browse before it armed are its own.
        var armed = clock.ArmedFor(BoundedPage.Deadline);
        var call = CallAsync(tool, browser);
        await clock.AdvancePastAsync(BoundedPage.Deadline, previously: armed);
        var answer = await call.WaitAsync(TimeSpan.FromSeconds(30));

        Code(answer).ShouldBe(ToolError.Codes.UnsupportedOperation, answer.ToJsonString());
        answer["message"]!.GetValue<string>().ShouldContain("stopped responding");
    }

    private static object NeverAnswered(IInvocation asked)
    {
        var answer = asked.Method.ReturnType.GetGenericArguments().Single();
        var pending = Activator.CreateInstance(typeof(TaskCompletionSource<>).MakeGenericType(answer))!;
        return pending.GetType().GetProperty(nameof(TaskCompletionSource<int>.Task))!.GetValue(pending)!;
    }

    [Theory]
    [InlineData("web_snapshot")]
    [InlineData("web_action")]
    [InlineData("web_screenshot")]
    public async Task ATabThatWasClosed_IsNotFound_AndNamesThePageToBrowseAgain(string tool)
    {
        await using var browser = await BrowserOnAPageAsync(page => page.SetupGet(p => p.IsClosed).Returns(true));

        var answer = await CallAsync(tool, browser);

        Code(answer).ShouldBe(ToolError.Codes.NotFound, answer.ToJsonString());
        answer["hint"]!.GetValue<string>().ShouldContain($"Browse {Url} again");
        answer["message"]!.GetValue<string>().ShouldNotContain("That ref", customMessage: "no ref was named");
    }

    [Theory]
    [InlineData("web_snapshot")]
    [InlineData("web_action")]
    [InlineData("web_screenshot")]
    public async Task NoSession_IsSessionNotFound(string tool)
    {
        await using var browser = new PlaywrightWebBrowser(wsEndpoint: "ws://dummy:9377/browser");

        var answer = await CallAsync(tool, browser);

        Code(answer).ShouldBe(ToolError.Codes.SessionNotFound, answer.ToJsonString());
        answer["hint"]!.GetValue<string>().ShouldContain("web_browse");
    }

    [Fact]
    public async Task APictureOfAPageThatStoppedResponding_IsNotToBeBrowsedAgain()
    {
        await using var browser = await BrowserOnAPageAsync(page =>
            page.Setup(p => p.MainFrame.EvaluateAsync<It.IsAnyType>(It.IsAny<string>(), It.IsAny<object?>()))
                .Throws(new PageUnresponsiveException(Url)));

        var note = (await new Images(browser).ViewAsync("i-1")).Notes.ShouldHaveSingleItem();

        note.ShouldContain("stopped responding");
        note.ShouldContain("another source");
        note.ShouldNotContain($"Browse {Url} again");
    }

    // The tab was closed because its page hung: "browse it again", said by the next call, sends the model straight
    // back to it.
    [Fact]
    public async Task WhatIsAskedOfAPageThatHungBefore_IsToldItHung_NotToBrowseItAgain()
    {
        await using var browser = await BrowserOnAPageAsync(page =>
        {
            var closed = false;
            page.SetupGet(p => p.IsClosed).Returns(() => closed);
            page.Setup(p => p.CloseAsync(It.IsAny<PageCloseOptions?>())).Callback(() => closed = true).Returns(Task.CompletedTask);
            page.Setup(p => p.MainFrame.EvaluateAsync<It.IsAnyType>(It.IsAny<string>(), It.IsAny<object?>()))
                .Throws(new PageUnresponsiveException(Url));
        });

        var notes = (await new Images(browser).ViewAsync("i-1", "i-2")).Notes;
        var next = await CallAsync("web_snapshot", browser);

        notes.Count.ShouldBe(2);
        notes.ShouldAllBe(note => note.Contains("another source") && !note.Contains($"Browse {Url} again"));
        next["message"]!.GetValue<string>().ShouldContain("stopped responding");
        next["hint"]!.GetValue<string>().ShouldContain("another source");
    }

    private static string Code(JsonNode answer) => answer["errorCode"]?.GetValue<string>() ?? "none";

    private static async Task<JsonNode> CallAsync(string tool, IWebBrowser browser) => tool switch
    {
        "web_browse" => await new Browse(browser).AtAsync("https://b.test/"),
        "web_snapshot" => await new Snapshot(browser).TakeAsync(),
        "web_action" => await new Actions(browser).BackAsync(),
        _ => await new Screenshot(browser).TakeAsync()
    };

    // The page is open and read before anything goes wrong with it: the wall is met by the call under test.
    private static async Task<PlaywrightWebBrowser> BrowserOnAPageAsync(
        Action<Mock<IPage>> thenGoesWrong, TimeProvider? clock = null)
    {
        var page = new Mock<IPage>();
        page.SetupGet(p => p.IsClosed).Returns(false);
        page.SetupGet(p => p.Url).Returns(Url);
        page.Setup(p => p.GotoAsync(It.IsAny<string>(), It.IsAny<PageGotoOptions?>()))
            .ReturnsAsync(Mock.Of<IResponse>(r => r.Status == 200 && r.Headers == new Dictionary<string, string>()));
        page.Setup(p => p.ContentAsync()).ThrowsAsync(new InvalidOperationException("open, and read no further"));
        var context = new Mock<IBrowserContext>();
        context.Setup(c => c.NewPageAsync()).ReturnsAsync(page.Object);
        var opened = new Mock<IBrowser>();
        opened.SetupGet(b => b.IsConnected).Returns(true);
        opened.Setup(b => b.NewContextAsync(It.IsAny<BrowserNewContextOptions?>())).ReturnsAsync(context.Object);
        var browser = new PlaywrightWebBrowser(
            wsEndpoint: "ws://dummy:9377/browser", browserFactory: () => Task.FromResult(opened.Object), clock: clock);

        await browser.NavigateAsync(new BrowseRequest("s", Url) { Caller = JudgmentCaller.None });
        thenGoesWrong(page);
        return browser;
    }

    private sealed class Browse(IWebBrowser browser) : WebBrowseTool(browser)
    {
        public async Task<JsonNode> AtAsync(string url) =>
            (await RunAsync("s", JudgmentCaller.None, null, url, null, 10000, 0,
                useReadability: false, scrollToLoad: false, scrollSteps: 3, snapshot: false, CancellationToken.None)).Envelope;
    }

    private sealed class Snapshot(IWebBrowser browser) : WebSnapshotTool(browser)
    {
        public async Task<JsonNode> TakeAsync() => (await RunAsync("s", null, null, null, CancellationToken.None)).Envelope;
    }

    private sealed class Actions(IWebBrowser browser) : WebActionTool(browser)
    {
        public async Task<JsonNode> BackAsync() =>
            ToJson(await ExecuteAsync("s", null, WebActionType.Back, null, null, false, false, CancellationToken.None));
    }

    private sealed class Screenshot(IWebBrowser browser) : WebScreenshotTool(browser)
    {
        public async Task<JsonNode> TakeAsync() => (await RunAsync("s", null, false, CancellationToken.None)).Envelope;
    }

    private sealed class Images(IWebBrowser browser) : ViewImageTool(browser)
    {
        public Task<ViewImageToolResult> ViewAsync(params string[] imageRefs) =>
            RunAsync("s", imageRefs, modelAcceptsImages: true, CancellationToken.None);
    }
}