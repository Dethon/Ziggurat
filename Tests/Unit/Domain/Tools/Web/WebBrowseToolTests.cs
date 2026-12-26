using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.Judgments;
using Domain.Tools.Web;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Web;

public class WebBrowseToolTests
{
    private readonly Mock<IWebBrowser> _browser = new();

    [Fact]
    public async Task ASnapshotRequestedWithTheBrowse_AsksForThePageTheBrowseLandedOn()
    {
        // Parallel browses of one session land on different tabs; a follow-up snapshot that just
        // takes "the current tab" can attach another browse's refs to this browse's text — the
        // silent wrong-target answer routed refs exist to prevent. The snapshot names the page.
        SetUpNavigate(Result("https://landed.test/final"));
        SnapshotRequest? seen = null;
        _browser
            .Setup(b => b.SnapshotAsync(It.IsAny<SnapshotRequest>(), It.IsAny<CancellationToken>()))
            .Callback<SnapshotRequest, CancellationToken>((r, _) => seen = r)
            .ReturnsAsync(new SnapshotResult("s", "https://landed.test/final", "- link", 1, null));

        await new TestableWebBrowseTool(_browser.Object).RunAsync(snapshot: true);

        seen.ShouldNotBeNull();
        seen.ForUrl.ShouldBe("https://landed.test/final");
    }

    // A refusal carries no words of its own: told as an empty listing, it reads as a page with nothing on it.
    [Fact]
    public async Task ASnapshotTheBrowserRefused_IsSaidSo_NotListedAsEmpty()
    {
        SetUpNavigate(Result("https://a.test/"));
        _browser
            .Setup(b => b.SnapshotAsync(It.IsAny<SnapshotRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SnapshotResult("s", "https://a.test/", null, 0, null) { Refusal = SnapshotRefusal.InvalidSelector });

        var result = await new TestableWebBrowseTool(_browser.Object).RunAsync(snapshot: true);

        result.Envelope["snapshotError"]!.GetValue<string>().ShouldContain("is not a CSS selector");
        result.Envelope["refCount"].ShouldBeNull();
        result.Snapshot.ShouldBeNull();
    }

    [Fact]
    public async Task ATruncatedPage_NamesTheOffsetTheNextWindowStartsAt()
    {
        // Truncation backs the cut up past a partial image entry or to a newline, so the window
        // ends short of offset + maxLength. Paging by maxLength then skips what the back-up left —
        // including entries the envelope just promised lay ahead. The envelope names the exact
        // continuation the processor measured.
        SetUpNavigate(Result("https://a.test/", content: new string('x', 700),
            contentLength: 5000, truncated: true) with
        { NextOffset = 1680 });

        var result = await new TestableWebBrowseTool(_browser.Object).RunAsync(offset: 1000);

        result.Envelope["nextOffset"]!.GetValue<int>().ShouldBe(1680);
    }

    // A url the server has no page for arrives as an empty document with a 404 behind it. Reported
    // as a success with no title and no content, it read as "an empty page" — and a model that had
    // guessed the url went on to guess the next one. The status is the difference.
    [Fact]
    public async Task APageTheServerDoesNotHave_IsReportedAsNotFound_NotAsAnEmptySuccess()
    {
        SetUpNavigate(Result("https://a.test/archivo/2024", content: "", contentLength: 0) with
        { HttpStatus = 404 });

        var result = await new TestableWebBrowseTool(_browser.Object).RunAsync();

        result.Envelope["status"]!.GetValue<string>().ShouldBe("not_found");
        result.Envelope["httpStatus"]!.GetValue<int>().ShouldBe(404);
        result.Envelope["hint"]!.GetValue<string>().ShouldContain("no page at this url");
    }

    [Fact]
    public async Task AServerError_IsReportedWithItsStatus()
    {
        SetUpNavigate(Result("https://a.test/", content: "", contentLength: 0) with { HttpStatus = 503 });

        var result = await new TestableWebBrowseTool(_browser.Object).RunAsync();

        result.Envelope["status"]!.GetValue<string>().ShouldBe("http_error");
        result.Envelope["httpStatus"]!.GetValue<int>().ShouldBe(503);
    }

    // A check answers with a refusal's status too, and what to do about it is another thing.
    [Theory]
    [InlineData(BotWallKind.Person, "captcha_required", "person's to answer")]
    [InlineData(BotWallKind.Refused, "blocked", "Do not retry")]
    [InlineData(BotWallKind.Button, "click_through", "Click it with web_action")]
    public async Task ACheckInThePagesPlace_IsReportedAsOne_WithWhatToDo(BotWallKind kind, string status, string advice)
    {
        SetUpNavigate(Result("https://a.test/") with { HttpStatus = 403, Wall = new BotWall("Cloudflare", kind) });

        var result = await new TestableWebBrowseTool(_browser.Object).RunAsync();

        result.Envelope["status"]!.GetValue<string>().ShouldBe(status);
        var hint = result.Envelope["hint"]!.GetValue<string>();
        hint.ShouldContain("Cloudflare");
        hint.ShouldContain(advice);
    }

    [Fact]
    public async Task APageThatLoaded_CarriesItsStatus_AndStaysASuccess()
    {
        SetUpNavigate(Result("https://a.test/") with { HttpStatus = 200 });

        var result = await new TestableWebBrowseTool(_browser.Object).RunAsync();

        result.Envelope["status"]!.GetValue<string>().ShouldBe("success");
        result.Envelope["httpStatus"]!.GetValue<int>().ShouldBe(200);
    }

    // The modal judgment is the one thing the browse hands the turn to: its client keeps a local
    // turn local and bills the rest to whoever asked.
    [Fact]
    public async Task TheTurnBehindTheCall_RidesTheBrowseRequest()
    {
        var caller = new JudgmentCaller("z-ai/glm-5", "fran", "jonas", "conv-7");
        BrowseRequest? seen = null;
        _browser
            .Setup(b => b.NavigateAsync(It.IsAny<BrowseRequest>(), It.IsAny<CancellationToken>()))
            .Callback<BrowseRequest, CancellationToken>((r, _) => seen = r)
            .ReturnsAsync(Result("https://a.test/"));

        await new TestableWebBrowseTool(_browser.Object).RunAsync(caller: caller);

        seen.ShouldNotBeNull().Caller.ShouldBe(caller);
    }

    // Saved logins the server cannot open are a refusal nothing retries: browsing on would be the
    // person silently logged out of everything.
    [Fact]
    public async Task UnreadableSavedLogins_AreRefusedAsUnsupported_NotRetried()
    {
        SetUpNavigate(Result("https://a.test/") with
        {
            Status = BrowseStatus.LoginsUnreadable,
            ErrorMessage = "The remembered logins of 'fran' cannot be read: the configured key does not open them."
        });

        var result = await new TestableWebBrowseTool(_browser.Object).RunAsync();

        result.Envelope["errorCode"]!.GetValue<string>().ShouldBe("unsupported_operation");
        result.Envelope["retryable"]!.GetValue<bool>().ShouldBeFalse();
        result.Envelope["message"]!.GetValue<string>().ShouldContain("cannot be read");
    }

    // A shop answers nobody with its sign-in page. Read beside a tab the person is logged in on, that
    // page once went to them as a login to redo — after the order it seemed to block had gone through.
    [Fact]
    public async Task AnAnonymousBrowse_OfASiteOpenAsThePerson_SaysWhoseCookiesItCarried()
    {
        SetUpNavigate(Result("https://shop.test/signin") with { SiteOpenAsPerson = true });

        var result = await new TestableWebBrowseTool(_browser.Object).RunAsync();

        var note = result.Envelope["note"]!.GetValue<string>();
        note.ShouldContain("nobody's cookies");
        note.ShouldContain("asMe");
        note.ShouldContain("sign-in");
    }

    [Fact]
    public async Task AnyOtherBrowse_CarriesNoSuchNote()
    {
        SetUpNavigate(Result("https://a.test/"));

        var result = await new TestableWebBrowseTool(_browser.Object).RunAsync();

        result.Envelope.AsObject().ContainsKey("note").ShouldBeFalse();
    }

    // Every failed browse was internal_error, which the taxonomy calls retryable: a blocked site and a
    // domain that does not exist were both worth trying again.
    [Theory]
    [InlineData(BrowseFailure.Blocked, "permission_denied", false)]
    [InlineData(BrowseFailure.NoSuchSite, "not_found", false)]
    [InlineData(BrowseFailure.Unreachable, "transient_dependency", true)]
    [InlineData(BrowseFailure.Insecure, "unsupported_operation", false)]
    [InlineData(BrowseFailure.NotAPage, "unsupported_operation", false)]
    public async Task AFailedBrowse_IsTheCodeOfWhatWentWrong(BrowseFailure failure, string code, bool retryable)
    {
        SetUpNavigate(Result("https://a.test/") with
        {
            Status = BrowseStatus.Error,
            ErrorMessage = "what happened",
            Failure = failure
        });

        var result = await new TestableWebBrowseTool(_browser.Object).RunAsync();

        result.Envelope["errorCode"]!.GetValue<string>().ShouldBe(code);
        result.Envelope["retryable"]!.GetValue<bool>().ShouldBe(retryable);
        result.Envelope["message"]!.GetValue<string>().ShouldBe("what happened");
        // Its own way on, never the code's stock one ("ask the user to grant it" of a site that blocks robots).
        result.Envelope["hint"]!.GetValue<string>().ShouldNotContain("grant");
    }

    // An address that is a file was a dead end: the browse now keeps the file, and its answer says where.
    [Fact]
    public async Task AnAddressThatIsAFile_IsAnsweredWithWhereTheFileWasKept()
    {
        SetUpNavigate(Result("https://a.test/report.pdf") with
        {
            Status = BrowseStatus.Error,
            ErrorMessage = "That address is a file.",
            Failure = BrowseFailure.NotAPage,
            Downloads = [new PageDownload("report.pdf", "https://a.test/report.pdf") { Path = "/web/report.pdf", Bytes = 9 }]
        });

        var result = await new TestableWebBrowseTool(_browser.Object).RunAsync();

        result.Envelope["errorCode"]!.GetValue<string>().ShouldBe("unsupported_operation");
        result.Envelope["hint"]!.GetValue<string>().ShouldContain("/web/report.pdf");
        result.Envelope["downloads"]!.AsArray().ShouldHaveSingleItem()!["path"]!.GetValue<string>().ShouldBe("/web/report.pdf");
    }

    private void SetUpNavigate(BrowseResult result) =>
        _browser
            .Setup(b => b.NavigateAsync(It.IsAny<BrowseRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

    private static BrowseResult Result(
        string url, string content = "body", int contentLength = 4, bool truncated = false) =>
        new("s", url, BrowseStatus.Success, "Title", content, contentLength, truncated,
            null, null, null, null);

    private sealed class TestableWebBrowseTool(IWebBrowser browser) : WebBrowseTool(browser)
    {
        public Task<WebBrowseToolResult> RunAsync(
            int offset = 0, bool snapshot = false, JudgmentCaller? caller = null) =>
            RunAsync("s", caller ?? JudgmentCaller.None, null, "https://a.test/", null, 10000, offset,
                useReadability: false, scrollToLoad: false, scrollSteps: 3, snapshot,
                CancellationToken.None);
    }
}