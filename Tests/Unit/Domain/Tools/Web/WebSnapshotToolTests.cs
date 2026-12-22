using Domain.Contracts;
using Domain.Tools;
using Domain.Tools.Web;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Web;

public class WebSnapshotToolTests
{
    private readonly Mock<IWebBrowser> _browser = new();
    private readonly TestableWebSnapshotTool _tool;

    public WebSnapshotToolTests()
    {
        _tool = new TestableWebSnapshotTool(_browser.Object);
    }

    [Fact]
    public async Task RunAsync_Success_BodySeparateFromEnvelope()
    {
        var snapshot = "main \"role=main\"\n  link \"href=/about\" e-1\n  button \"Submit\" e-2";
        _browser.Setup(b => b.SnapshotAsync(It.IsAny<SnapshotRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SnapshotResult(
                SessionId: "s1",
                Url: "https://example.com",
                Snapshot: snapshot,
                RefCount: 2,
                ErrorMessage: null));

        var result = await _tool.TestRun("s1", null, CancellationToken.None);

        result.Body.ShouldBe(snapshot);
        var envelope = result.Envelope.AsObject();
        envelope.ContainsKey("snapshot").ShouldBeFalse();
        envelope["status"]!.GetValue<string>().ShouldBe("success");
        envelope["sessionId"]!.GetValue<string>().ShouldBe("s1");
        envelope["url"]!.GetValue<string>().ShouldBe("https://example.com");
        envelope["refCount"]!.GetValue<int>().ShouldBe(2);
    }

    [Fact]
    public async Task RunAsync_Error_BodyIsNull()
    {
        _browser.Setup(b => b.SnapshotAsync(It.IsAny<SnapshotRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SnapshotResult(
                SessionId: "s1",
                Url: null,
                Snapshot: null,
                RefCount: 0,
                ErrorMessage: "snapshot failed"));

        var result = await _tool.TestRun("s1", null, CancellationToken.None);

        result.Body.ShouldBeNull();
        result.Envelope.AsObject()["ok"]!.GetValue<bool>().ShouldBeFalse();
    }

    [Fact]
    public async Task RunAsync_ASelectorThatMatchedNothing_IsPartialAndSaysSo()
    {
        _browser.Setup(b => b.SnapshotAsync(It.IsAny<SnapshotRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SnapshotResult("s1", "https://example.com", "", 0, null) { SelectorMatches = 0 });

        var result = await _tool.TestRun("s1", "#acrPopover", CancellationToken.None);

        result.Envelope["status"]!.GetValue<string>().ShouldBe("partial");
        result.Body.ShouldBe("CSS selector '#acrPopover' did not match any elements");
    }

    [Fact]
    public async Task RunAsync_ASelectorThatMatchedOnlyText_SendsItsTextToWebBrowse()
    {
        _browser.Setup(b => b.SnapshotAsync(It.IsAny<SnapshotRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SnapshotResult("s1", "https://example.com", "", 0, null) { SelectorMatches = 2 });

        var result = await _tool.TestRun("s1", "#price, #stock", CancellationToken.None);

        result.Envelope["status"]!.GetValue<string>().ShouldBe("success");
        var body = result.Body.ShouldNotBeNull();
        body.ShouldContain("matched 2 elements");
        body.ShouldContain("web_browse");
    }

    // The model never sees the page's markup, so a selector is a guess, and a guess in another
    // tool's dialect (":has-text") came back as the browser's stack trace under internal_error.
    [Fact]
    public async Task RunAsync_ASelectorTheBrowserCannotParse_IsTheCallersMistake_AndPointsAtFind()
    {
        _browser.Setup(b => b.SnapshotAsync(It.IsAny<SnapshotRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SnapshotResult("s1", "https://example.com", null, 0, null) { Refusal = SnapshotRefusal.InvalidSelector });

        var result = await _tool.TestRun("s1", "table:has-text(\"Update\")", CancellationToken.None);

        result.Body.ShouldBeNull();
        result.Envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InvalidArgument);
        result.Envelope["message"]!.GetValue<string>().ShouldContain("table:has-text(\"Update\")");
        result.Envelope["hint"]!.GetValue<string>().ShouldContain("find");
    }

    [Fact]
    public async Task RunAsync_FindAndNear_ReachTheBrowser()
    {
        SnapshotRequest? asked = null;
        _browser.Setup(b => b.SnapshotAsync(It.IsAny<SnapshotRequest>(), It.IsAny<CancellationToken>()))
            .Callback<SnapshotRequest, CancellationToken>((request, _) => asked = request)
            .ReturnsAsync(new SnapshotResult("s1", "https://example.com", "- button \"Pay\" [ref=e-4]", 1, null));

        await _tool.TestRun("s1", null, CancellationToken.None, find: "pay", near: "e-4");

        asked.ShouldNotBeNull().Find.ShouldBe("pay");
        asked.Near.ShouldBe("e-4");
    }

    [Fact]
    public async Task RunAsync_AFindThatNamedNothing_SaysSo_AndWhereWordsAreRead()
    {
        _browser.Setup(b => b.SnapshotAsync(It.IsAny<SnapshotRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SnapshotResult("s1", "https://example.com", "", 0, null));

        var result = await _tool.TestRun("s1", null, CancellationToken.None, find: "refund");

        result.Envelope["status"]!.GetValue<string>().ShouldBe("partial");
        var body = result.Body.ShouldNotBeNull();
        body.ShouldContain("\"refund\"");
        body.ShouldContain("web_browse");
    }

    [Fact]
    public async Task RunAsync_ANearWhoseRefIsGone_IsAnElementNotFound()
    {
        _browser.Setup(b => b.SnapshotAsync(It.IsAny<SnapshotRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SnapshotResult("s1", "https://example.com", null, 0, null) { Refusal = SnapshotRefusal.RefGone });

        var result = await _tool.TestRun("s1", null, CancellationToken.None, near: "e-9");

        result.Envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.ElementNotFound);
        result.Envelope["message"]!.GetValue<string>().ShouldContain("e-9");
    }

    [Theory]
    [InlineData(PageLookReason.Drawn, "web_action")]
    [InlineData(PageLookReason.Unnamed, "7 controls")]
    public async Task RunAsync_APageBetterSeenThanListed_SaysWhy_AndAnyOtherSaysNothing(PageLookReason reason, string told)
    {
        var plain = new SnapshotResult("s1", "https://example.com", "- button [ref=e-1]", 1, null);
        _browser.SetupSequence(b => b.SnapshotAsync(It.IsAny<SnapshotRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(plain with { Look = new PageLook(reason, 7) })
            .ReturnsAsync(plain);

        var hint = (await _tool.TestRun("s1", null, CancellationToken.None)).Envelope["lookHint"]!.GetValue<string>();
        hint.ShouldContain("web_screenshot");
        hint.ShouldContain(told);

        (await _tool.TestRun("s1", null, CancellationToken.None)).Envelope.AsObject().ContainsKey("lookHint").ShouldBeFalse();
    }

    private class TestableWebSnapshotTool(IWebBrowser browser) : WebSnapshotTool(browser)
    {
        public Task<WebSnapshotToolResult> TestRun(
            string sessionId, string? selector, CancellationToken ct, string? find = null, string? near = null)
            => RunAsync(sessionId, selector, find, near, ct);
    }
}