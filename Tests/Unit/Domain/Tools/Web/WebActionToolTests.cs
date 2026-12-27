using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.Web;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Web;

// The stale-ref walls as web_action speaks them: one test per wall, each sentence naming its own
// recovery, and no two refusals reading alike.
public class WebActionToolTests
{
    private readonly Mock<IWebBrowser> _browser = new();

    [Fact]
    public async Task ASupersededRef_SaysToSnapshotOrBrowseTheStillOpenPageAgain()
    {
        var envelope = await RunAsync(new WebActionResult(
            "s", WebActionStatus.RefSuperseded, null, false, null, null,
            RefUrl: "https://shop.test/product"));

        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.ElementNotFound);
        envelope["message"]!.GetValue<string>().ShouldContain("https://shop.test/product");
        var hint = envelope["hint"]!.GetValue<string>();
        hint.ShouldContain("web_snapshot");
        hint.ShouldContain("web_browse");
    }

    // A ref from the page the click left behind: the tab moved on to the next page, and "browse
    // it again" is the second browse the browser's own back exists to avoid. The wall names both
    // addresses and the recovery is the back action.
    [Fact]
    public async Task ASupersededRef_WhoseTabHasNavigatedOn_SaysToGoBack_NotToBrowseAgain()
    {
        var envelope = await RunAsync(new WebActionResult(
            "s", WebActionStatus.RefSuperseded, "https://shop.test/product/42", false, null, null,
            RefUrl: "https://shop.test/product"));

        var message = envelope["message"]!.GetValue<string>();
        message.ShouldContain("https://shop.test/product");
        message.ShouldContain("https://shop.test/product/42");
        var hint = envelope["hint"]!.GetValue<string>();
        hint.ShouldContain("back");
        hint.ShouldNotContain("web_browse");
    }

    [Fact]
    public async Task ARefWhoseTabWasClosed_NamesTheUrlToBrowseAgain()
    {
        var envelope = await RunAsync(new WebActionResult(
            "s", WebActionStatus.RefClosed, null, false, null, null,
            RefUrl: "https://old.test/article"));

        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.NotFound);
        envelope["message"]!.GetValue<string>().ShouldContain("https://old.test/article");
        envelope["message"]!.GetValue<string>().ShouldContain("closed");
        envelope["hint"]!.GetValue<string>().ShouldContain("Browse https://old.test/article again");
    }

    [Fact]
    public async Task EveryRefusal_ReadsDifferentlyFromEveryOther()
    {
        var refusals = new List<string>();
        foreach (var result in new[]
                 {
                     new WebActionResult("s", WebActionStatus.SessionNotFound, null, false, null,
                         "Session not found. Use web_browse first."),
                     new WebActionResult("s", WebActionStatus.ElementNotFound, null, false, null,
                         "Element e-3 is no longer on the page."),
                     new WebActionResult("s", WebActionStatus.Timeout, null, false, null,
                         "Operation timed out."),
                     new WebActionResult("s", WebActionStatus.RefSuperseded, null, false, null,
                         null, RefUrl: "https://a.test/"),
                     new WebActionResult("s", WebActionStatus.RefClosed, null, false, null,
                         null, RefUrl: "https://a.test/")
                 })
        {
            var envelope = await RunAsync(result);
            refusals.Add(envelope["message"]!.GetValue<string>());
        }

        refusals.Distinct().Count().ShouldBe(refusals.Count);
    }

    [Fact]
    public async Task AnImageRef_IsRefusedByNameWithoutTouchingThePage()
    {
        // The other namespace's promised half: view_image refuses e-3 by name, and web_action
        // refuses i-3 the same way — not with "the page may have changed" for a ref that was
        // never an element's.
        var envelope = await new TestableWebActionTool(_browser.Object).RunAsync(@ref: "i-3");

        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InvalidArgument);
        envelope["message"]!.GetValue<string>().ShouldContain("i-3");
        envelope["message"]!.GetValue<string>().ShouldContain("view_image");
        _browser.Verify(
            b => b.ActionAsync(It.IsAny<WebActionRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ADragWhoseTargetIsAnImageRef_IsRefusedByName()
    {
        var envelope = await new TestableWebActionTool(_browser.Object)
            .RunAsync(@ref: "e-1", action: WebActionType.Drag, endRef: "i-2");

        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InvalidArgument);
        envelope["message"]!.GetValue<string>().ShouldContain("i-2");
        _browser.Verify(
            b => b.ActionAsync(It.IsAny<WebActionRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // The action's answer lists refs, not text, and the way to the text is a browse of the address it
    // landed on — which reads the tab as it stands.
    [Fact]
    public async Task AnActionThatNavigated_SaysABrowseOfTheAddressReadsThePageAsItStands()
    {
        var envelope = await RunAsync(new WebActionResult(
            "s", WebActionStatus.Success, "https://shop.test/placed", true, "- link", null));

        var next = envelope["nextStep"]!.GetValue<string>();
        next.ShouldContain("web_browse");
        next.ShouldContain("as it stands");
        next.ShouldNotContain("asMe");
        envelope.AsObject().ContainsKey("asMe").ShouldBeFalse();
    }

    // What the page says comes with the answer: a browse is only for the rest of a long page.
    [Fact]
    public async Task AnActionThatNavigated_CarriesWhatThePageSays_AndSendsNobodyToReadItAgain()
    {
        var envelope = await RunAsync(new WebActionResult(
            "s", WebActionStatus.Success, "https://shop.test/placed", true, "- link", null)
        {
            PageText = new PageOpening("Order placed", "Your order 4471 arrives on Tuesday.", false)
        });

        envelope["title"]!.GetValue<string>().ShouldBe("Order placed");
        envelope["pageText"]!.GetValue<string>().ShouldBe("Your order 4471 arrives on Tuesday.");
        envelope["nextStep"]!.GetValue<string>().ShouldNotContain("web_browse");
    }

    [Fact]
    public async Task AnActionThatNavigatedToALongPage_SaysABrowseReadsTheRest()
    {
        var envelope = await RunAsync(new WebActionResult(
            "s", WebActionStatus.Success, "https://shop.test/terms", true, "- link", null)
        {
            PageText = new PageOpening(null, "Terms Clause. Clause.", true),
            AsPerson = true
        });

        envelope.AsObject().ContainsKey("title").ShouldBeFalse();
        var next = envelope["nextStep"]!.GetValue<string>();
        next.ShouldContain("opening");
        next.ShouldContain("web_browse");
        next.ShouldContain("asMe");
    }

    // On a person's tab that browse must name them: without asMe it is the anonymous context's, and
    // the shop's sign-in page there was once handed to the person as a login they did not need.
    [Fact]
    public async Task AnActionThatNavigatedAPersonsTab_SaysTheBrowseCarriesAsMe_AndTheEnvelopeSaysWhoseTabItWas()
    {
        var envelope = await RunAsync(new WebActionResult(
            "s", WebActionStatus.Success, "https://shop.test/placed", true, "- link", null)
        { AsPerson = true });

        envelope["asMe"]!.GetValue<bool>().ShouldBeTrue();
        var next = envelope["nextStep"]!.GetValue<string>();
        next.ShouldContain("asMe");
        next.ShouldContain("as it stands");
    }

    [Fact]
    public async Task ACallThatCannotBeCarriedOutAsWritten_IsTheCallersMistake()
    {
        var envelope = await RunAsync(new WebActionResult(
            "s", WebActionStatus.InvalidRequest, "https://a.test/", false, null, "'Excape' is not a key."));

        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InvalidArgument);
        envelope["retryable"]!.GetValue<bool>().ShouldBeFalse();
        envelope["message"]!.GetValue<string>().ShouldBe("'Excape' is not a key.");
    }

    [Fact]
    public async Task AFileThePageHandedOver_IsNamed_AndSaidNotToHaveBeenKept()
    {
        var envelope = await RunAsync(new WebActionResult(
            "s", WebActionStatus.Success, "https://a.test/", false, "[Click on e-1]\n[no visible changes]", null)
        {
            Downloads = [new PageDownload("orders.csv", "https://a.test/export")],
            Note = "Scrolled to 900 of 2000 px."
        });

        var file = envelope["downloads"]!.AsArray().ShouldHaveSingleItem()!;
        file["filename"]!.GetValue<string>().ShouldBe("orders.csv");
        file["url"]!.GetValue<string>().ShouldBe("https://a.test/export");
        file.AsObject().ContainsKey("path").ShouldBeFalse();
        envelope["downloadHint"]!.GetValue<string>().ShouldContain("was not kept");
        envelope["note"]!.GetValue<string>().ShouldBe("Scrolled to 900 of 2000 px.");
    }

    [Fact]
    public async Task AFileThatWasKept_IsToldByItsPath_AndOneThatWasNotByWhy()
    {
        var envelope = await RunAsync(new WebActionResult(
            "s", WebActionStatus.Success, "https://a.test/", false, "[Click on e-1]\n[no visible changes]", null)
        {
            Downloads =
            [
                new PageDownload("orders.csv", "https://a.test/export") { Path = "/web/orders.csv", Bytes = 15 },
                new PageDownload("film.mkv", "https://a.test/film") { NotKept = "it would not fit" }
            ]
        });

        var files = envelope["downloads"]!.AsArray();
        files[0]!["path"]!.GetValue<string>().ShouldBe("/web/orders.csv");
        files[0]!["bytes"]!.GetValue<long>().ShouldBe(15);
        files[0]!.AsObject().ContainsKey("notKept").ShouldBeFalse();
        files[1]!["notKept"]!.GetValue<string>().ShouldBe("it would not fit");
        files[1]!.AsObject().ContainsKey("path").ShouldBeFalse();
        envelope["downloadHint"]!.GetValue<string>().ShouldContain("`path`");
    }

    // What stopped a gesture is the browser's to say, where it could: the advice is for that block.
    [Fact]
    public async Task ATimeout_CarriesTheAdviceForWhatBlockedIt()
    {
        var envelope = await RunAsync(new WebActionResult(
            "s", WebActionStatus.Timeout, "https://a.test/", false, null, "Element e-1 is disabled.")
        {
            Hint = "Look at what the page still wants first."
        });

        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.Timeout);
        envelope["message"]!.GetValue<string>().ShouldBe("Element e-1 is disabled.");
        envelope["hint"]!.GetValue<string>().ShouldBe("Look at what the page still wants first.");
    }

    // The page's question was cancelled because nobody had read it: the answer carries its words and
    // says how a yes is given, and that the yes is the person's to cover.
    [Fact]
    public async Task ACancelledQuestion_IsToldWithItsWords_AndHowToSayYes()
    {
        var envelope = await RunAsync(new WebActionResult("s", WebActionStatus.Success, "https://a.test/", false, "", null)
        {
            Dialogs = [new PageDialog("confirm", "Delete 3 files?", Accepted: false)]
        });

        var dialog = envelope["dialogs"]!.AsArray().Single()!;
        dialog["type"]!.GetValue<string>().ShouldBe("confirm");
        dialog["message"]!.GetValue<string>().ShouldBe("Delete 3 files?");
        dialog["answer"]!.GetValue<string>().ShouldBe("cancelled");
        envelope["dialogHint"]!.GetValue<string>().ShouldContain("acceptDialog");
    }

    [Fact]
    public async Task ANoticeOrAnAcceptedQuestion_IsTold_WithoutAskingForAnything()
    {
        var envelope = await RunAsync(new WebActionResult("s", WebActionStatus.Success, "https://a.test/", false, "", null)
        {
            Dialogs =
            [
                new PageDialog("alert", "Saved.", Accepted: true),
                new PageDialog("confirm", "Delete 3 files?", Accepted: true)
            ]
        });

        envelope["dialogs"]!.AsArray().Select(d => d!["answer"]!.GetValue<string>())
            .ShouldBe(["acknowledged", "accepted"]);
        envelope["dialogHint"].ShouldBeNull();
    }

    [Fact]
    public async Task AnActionThatRaisedNoDialog_SaysNothingOfThem()
    {
        var envelope = await RunAsync(new WebActionResult("s", WebActionStatus.Success, "https://a.test/", false, "", null));

        envelope["dialogs"].ShouldBeNull();
    }

    // A question the page asked while the action was failing was cancelled and then told to nobody.
    [Fact]
    public async Task AFailure_StillTellsWhatThePageAskedMeanwhile()
    {
        var envelope = await RunAsync(new WebActionResult(
            "s", WebActionStatus.Timeout, "https://a.test/", false, null, "The page has not said \"Deleted\".")
        {
            Dialogs = [new PageDialog("confirm", "Delete everything?", Accepted: false)]
        });

        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.Timeout);
        var asked = envelope["dialogs"]!.AsArray().ShouldHaveSingleItem()!;
        asked["message"]!.GetValue<string>().ShouldBe("Delete everything?");
        asked["answer"]!.GetValue<string>().ShouldBe("cancelled");
    }

    // The refs that took the place of a stale one come with its refusal, under a name that says what they are.
    [Fact]
    public async Task AGoneRef_IsRefusedWithWhatThePageHasInstead()
    {
        var envelope = await RunAsync(new WebActionResult(
            "s", WebActionStatus.ElementNotFound, "https://shop.test/", false, "- button \"Pay\" [ref=e-9]", "Gone.")
        { Hint = "Act on it." });

        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.ElementNotFound);
        envelope["newOnThePage"]!.GetValue<string>().ShouldContain("[ref=e-9]");
        envelope.AsObject().ContainsKey("snapshot").ShouldBeFalse();
    }

    // A click that led to an error page is told as one: its words alone read as the page meant.
    [Theory]
    [InlineData(404, true)]
    [InlineData(200, false)]
    [InlineData(null, false)]
    public async Task APageTheServerRefused_IsToldWithItsStatus(int? status, bool told)
    {
        var envelope = await RunAsync(new WebActionResult(
            "s", WebActionStatus.Success, "https://shop.test/pay", true, "- heading \"Oops\"", null)
        { HttpStatus = status });

        envelope["status"]!.GetValue<string>().ShouldBe("success");
        ((int?)envelope["httpStatus"]).ShouldBe(told ? status : null);
        envelope.AsObject().ContainsKey("httpHint").ShouldBe(told);
    }

    [Fact]
    public async Task AnActionThatLedToACheck_SaysWhose_InPlaceOfItsStatus()
    {
        var envelope = await RunAsync(new WebActionResult(
            "s", WebActionStatus.Success, "https://shop.test/pay", true, "- heading \"Press & Hold\"", null)
        { HttpStatus = 403, Wall = new BotWall("HUMAN", BotWallKind.Person) });

        envelope["wall"]!.GetValue<string>().ShouldBe("captcha_required");
        envelope["wallHint"]!.GetValue<string>().ShouldContain("HUMAN");
        envelope.AsObject().ContainsKey("httpHint").ShouldBeFalse();
    }

    // Its button is on the page and the model's to press; what the action was for may not have been done.
    [Fact]
    public async Task AnActionThatLedToAGate_SaysItsButtonGetsPastIt()
    {
        var envelope = await RunAsync(new WebActionResult(
            "s", WebActionStatus.Success, "https://shop.test/errors", true, "- button \"Continue\" [ref=e-1]", null)
        { HttpStatus = 200, Wall = new BotWall("Amazon", BotWallKind.Button) });

        envelope["wall"]!.GetValue<string>().ShouldBe("click_through");
        envelope["wallHint"]!.GetValue<string>().ShouldContain("Amazon");
    }

    // A block says what kind it is: a disabled button is not a slow one, and trying again changes nothing.
    [Theory]
    [InlineData(WebActionStatus.NotActionable, "unsupported_operation")]
    [InlineData(WebActionStatus.ElementNotFound, "element_not_found")]
    public async Task AFailureThatSaysWhatToDo_IsAnsweredWithThatAdvice(WebActionStatus status, string code)
    {
        var envelope = await RunAsync(new WebActionResult("s", status, "https://a.test/", false, null, "Element e-1 is disabled.")
        {
            Hint = "Look at what the page still wants first."
        });

        envelope["errorCode"]!.GetValue<string>().ShouldBe(code);
        envelope["retryable"]!.GetValue<bool>().ShouldBeFalse();
        envelope["hint"]!.GetValue<string>().ShouldBe("Look at what the page still wants first.");
    }

    // What the steps before the failed one raised was dropped with their answers.
    [Fact]
    public async Task AStepThatFails_StillTellsWhatTheStepsBeforeItRaised()
    {
        _browser
            .Setup(b => b.ActionAsync(It.IsAny<WebActionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((WebActionRequest request, CancellationToken _) => request.Ref == "e-1"
                ? new WebActionResult("s", WebActionStatus.Success, "https://a.test/", false, "[Click on e-1]", null)
                {
                    Dialogs = [new PageDialog("alert", "Saved", Accepted: true)],
                    Downloads = [new PageDownload("a.csv", "https://a.test/a") { Path = "/web/a.csv" }],
                    Note = "Scrolled to the top."
                }
                : new WebActionResult("s", WebActionStatus.Timeout, "https://a.test/", false, null, "Element e-2 is covered.")
                {
                    Dialogs = [new PageDialog("confirm", "Leave?", Accepted: false)]
                });

        var envelope = await new TestableWebActionTool(_browser.Object).RunStepsAsync(
            new WebActionStep("e-1"), new WebActionStep("e-2"));

        envelope["failedStep"]!.GetValue<int>().ShouldBe(2);
        envelope["dialogs"]!.AsArray().Select(d => d!["message"]!.GetValue<string>()).ShouldBe(["Saved", "Leave?"]);
        envelope["downloads"]!.AsArray().ShouldHaveSingleItem()!["path"]!.GetValue<string>().ShouldBe("/web/a.csv");
        envelope["changesSoFar"]!.GetValue<string>().ShouldContain("Scrolled to the top.");
    }

    [Fact]
    public async Task Steps_TellEveryStepsNote_NotOnlyTheLast()
    {
        _browser
            .Setup(b => b.ActionAsync(It.IsAny<WebActionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((WebActionRequest request, CancellationToken _) => new WebActionResult(
                "s", WebActionStatus.Success, "https://a.test/", false, $"[{request.Action} on the page]", null)
            {
                Note = request.Action == WebActionType.Scroll ? "Scrolled to 900 of 2000 px." : null
            });

        var envelope = await new TestableWebActionTool(_browser.Object).RunStepsAsync(
            new WebActionStep(null, WebActionType.Scroll, "down"), new WebActionStep(null, WebActionType.Press, "Escape"));

        envelope["snapshot"]!.GetValue<string>().ShouldContain("Scrolled to 900 of 2000 px.");
    }

    private async Task<JsonNode> RunAsync(WebActionResult result)
    {
        _browser
            .Setup(b => b.ActionAsync(It.IsAny<WebActionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);
        return await new TestableWebActionTool(_browser.Object).RunAsync();
    }

    [Fact]
    public async Task ADrag_EndsAtARefOrAtAPoint_NeverAtHalfOfEither()
    {
        var asked = new List<WebActionRequest>();
        _browser
            .Setup(b => b.ActionAsync(It.IsAny<WebActionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<WebActionRequest, CancellationToken>((request, _) => asked.Add(request))
            .ReturnsAsync(new WebActionResult("s", WebActionStatus.Success, "https://a.test/", false, "", null));
        var tool = new TestableWebActionTool(_browser.Object);

        JsonNode[] refused =
        [
            await tool.DragAsync("e-1", to: (5, null)),
            await tool.DragAsync("e-1", endRef: "e-2", to: (5, 6)),
            await tool.DragAsync(from: (1, 2)),
            await tool.DragAsync(from: (1, 2), endRef: "e-2"),
            await tool.DragAsync("e-1", to: (5, 6), action: WebActionType.Click)
        ];
        refused.ShouldAllBe(answer => answer["errorCode"]!.GetValue<string>() == ToolError.Codes.InvalidArgument);
        asked.ShouldBeEmpty();

        await tool.DragAsync("e-1", to: (5, 6));
        await tool.DragAsync(from: (1, 2), to: (5, 6));
        asked.Select(request => (request.Ref, request.Point, request.EndPoint)).ShouldBe(
        [
            ("e-1", null, new PagePoint(5, 6)), (null, new PagePoint(1, 2), new PagePoint(5, 6))
        ]);
    }

    // On a map each step was two calls: the action, and the picture to see what it did.
    [Fact]
    public async Task ThePictureAskedFor_ComesWithTheAnswer_OnceTheActionIsDone()
    {
        var order = new List<string>();
        var answer = new WebActionResult("s", WebActionStatus.Success, "https://a.test/map", false, "[Click on e-1]", null)
        { Look = new PageLook(PageLookReason.NothingChanged) };
        _browser.Setup(b => b.ActionAsync(It.IsAny<WebActionRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("act")).ReturnsAsync(() => answer);
        var shot = new ScreenshotResult("s", ScreenshotStatus.Success, "https://a.test/map", "Map", "image/jpeg", [1, 2])
        { Screen = 1, Screens = 1, Width = 1920, Height = 1080 };
        _browser.Setup(b => b.ScreenshotAsync(It.IsAny<ScreenshotRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("look")).ReturnsAsync(() => shot);
        var tool = new TestableWebActionTool(_browser.Object);

        var seen = await tool.SeenAsync(new WebActionStep("e-1"), new WebActionStep("e-2"));

        order.ShouldBe(["act", "act", "look"]);
        seen.Envelope["snapshot"]!.GetValue<string>().ShouldContain("Click on e-1");
        seen.Envelope.AsObject().ContainsKey("lookHint").ShouldBeFalse("it was told to look, with the picture beside it");
        // A point of it is a point of the next action.
        seen.Envelope["screenshot"]!["width"]!.GetValue<int>().ShouldBe(1920);
        PageImageResult.TryRead(seen.Image.ShouldNotBeNull().Envelope).ShouldNotBeNull().Screenshot.ShouldBe(true);

        // The action's own answer stands though the picture failed, and a failed action has none.
        shot = new ScreenshotResult("s", ScreenshotStatus.Error, ErrorMessage: "took too long");
        var blind = await tool.SeenAsync();
        blind.Image.ShouldBeNull();
        blind.Envelope["status"]!.GetValue<string>().ShouldBe("success");
        blind.Envelope["lookHint"]!.GetValue<string>().ShouldContain("web_screenshot");
        blind.Envelope["screenshotError"]!.GetValue<string>().ShouldContain("took too long");
        order.Clear();
        answer = answer with { Status = WebActionStatus.Timeout, ErrorMessage = "covered" };
        (await tool.SeenAsync()).Image.ShouldBeNull();
        order.ShouldBe(["act"]);
    }

    // Asked for beside an action, a picture says which wall it met in the words web_screenshot has for it.
    [Theory]
    [InlineData(ScreenshotStatus.TabClosed, null, "https://a.test/map, has since been closed", "Browse https://a.test/map again")]
    [InlineData(ScreenshotStatus.SessionNotFound, null, "No page is open", "Call web_browse")]
    [InlineData(ScreenshotStatus.Unresponsive, "The page at https://a.test/map stopped responding.", "stopped responding", WebBrowseTool.AnotherSource)]
    [InlineData(ScreenshotStatus.WithThePerson, "It is in the person's hands.", "in the person's hands", "")]
    [InlineData(ScreenshotStatus.Error, null, "The screenshot failed", "")]
    public async Task APictureAskedForWithAnAction_SaysWhichWallItMet(
        ScreenshotStatus status, string? told, string said, string hinted)
    {
        _browser.Setup(b => b.ActionAsync(It.IsAny<WebActionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebActionResult("s", WebActionStatus.Success, "https://a.test/map", false, "[Click on e-1]", null));
        _browser.Setup(b => b.ScreenshotAsync(It.IsAny<ScreenshotRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScreenshotResult("s", status, "https://a.test/map", ErrorMessage: told));

        var seen = await new TestableWebActionTool(_browser.Object).SeenAsync();

        seen.Envelope["status"]!.GetValue<string>().ShouldBe("success");
        var error = seen.Envelope["screenshotError"]!.GetValue<string>();
        error.ShouldContain(said);
        error.ShouldContain(hinted);
    }

    // A form of eight fields was eight calls, each a turn of the model: the fields go in one.
    [Fact]
    public async Task Steps_RunInOrder_AndAnswerWithWhatEachChanged()
    {
        var asked = new List<WebActionRequest>();
        _browser
            .Setup(b => b.ActionAsync(It.IsAny<WebActionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<WebActionRequest, CancellationToken>((request, _) => asked.Add(request))
            .ReturnsAsync((WebActionRequest request, CancellationToken _) => new WebActionResult(
                "s", WebActionStatus.Success, "https://a.test/form", false,
                $"[{request.Action} on {request.Ref}]\n[no visible changes]", null));

        var envelope = await new TestableWebActionTool(_browser.Object).RunStepsAsync(
            new WebActionStep("e-1", WebActionType.Fill, "Ada"),
            new WebActionStep("e-2", WebActionType.Fill, "Lovelace"),
            new WebActionStep("e-3"));

        asked.Select(request => (request.Ref, request.Action, request.Value)).ShouldBe(
        [
            ("e-1", WebActionType.Fill, "Ada"), ("e-2", WebActionType.Fill, "Lovelace"),
            ("e-3", WebActionType.Click, null)
        ]);
        envelope["status"]!.GetValue<string>().ShouldBe("success");
        envelope["stepsDone"]!.GetValue<int>().ShouldBe(3);
        envelope.AsObject().ContainsKey("stepsNotRun").ShouldBeFalse();
        var snapshot = envelope["snapshot"]!.GetValue<string>();
        snapshot.IndexOf("[Fill on e-1]", StringComparison.Ordinal).ShouldBeGreaterThanOrEqualTo(0);
        snapshot.IndexOf("[Click on e-3]", StringComparison.Ordinal)
            .ShouldBeGreaterThan(snapshot.IndexOf("[Fill on e-2]", StringComparison.Ordinal));
    }

    // The refs of the steps that follow belonged to the page left.
    [Fact]
    public async Task AStepThatNavigates_EndsTheRun_AndSaysWhatWasNotDone()
    {
        _browser
            .Setup(b => b.ActionAsync(It.IsAny<WebActionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((WebActionRequest request, CancellationToken _) => request.Ref == "e-2"
                ? new WebActionResult("s", WebActionStatus.Success, "https://a.test/next", true, "- heading \"Next\"", null)
                : new WebActionResult("s", WebActionStatus.Success, "https://a.test/form", false, "[Fill on e-1]", null));

        var envelope = await new TestableWebActionTool(_browser.Object).RunStepsAsync(
            new WebActionStep("e-1", WebActionType.Fill, "Ada"), new WebActionStep("e-2"), new WebActionStep("e-3"));

        envelope["stepsDone"]!.GetValue<int>().ShouldBe(2);
        envelope["stepsNotRun"]!.GetValue<int>().ShouldBe(1);
        envelope["stopped"]!.GetValue<string>().ShouldContain("navigated");
        envelope["url"]!.GetValue<string>().ShouldBe("https://a.test/next");
        envelope["navigationOccurred"]!.GetValue<bool>().ShouldBeTrue();
        envelope["snapshot"]!.GetValue<string>().ShouldContain("- heading \"Next\"");
        _browser.Verify(
            b => b.ActionAsync(It.Is<WebActionRequest>(r => r.Ref == "e-3"), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // What the question guards has not happened, and the steps after it assumed it had.
    [Fact]
    public async Task AStepWhoseQuestionWasCancelled_EndsTheRun()
    {
        _browser
            .Setup(b => b.ActionAsync(It.IsAny<WebActionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebActionResult("s", WebActionStatus.Success, "https://a.test/", false, "[Click on e-1]", null)
            {
                Dialogs = [new PageDialog("confirm", "Delete the draft?", false)]
            });

        var envelope = await new TestableWebActionTool(_browser.Object).RunStepsAsync(
            new WebActionStep("e-1"), new WebActionStep("e-2"));

        envelope["stepsDone"]!.GetValue<int>().ShouldBe(1);
        envelope["stepsNotRun"]!.GetValue<int>().ShouldBe(1);
        envelope["stopped"]!.GetValue<string>().ShouldContain("question");
        envelope["dialogs"]!.AsArray().Count.ShouldBe(1);
    }

    [Fact]
    public async Task AStepThatFails_IsTheAnswer_WithWhatWasDoneBeforeIt()
    {
        _browser
            .Setup(b => b.ActionAsync(It.IsAny<WebActionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((WebActionRequest request, CancellationToken _) => request.Ref == "e-2"
                ? new WebActionResult("s", WebActionStatus.ElementNotFound, "https://a.test/", false, null, "Element e-2 is gone.")
                : new WebActionResult("s", WebActionStatus.Success, "https://a.test/", false, "[Fill on e-1]", null));

        var envelope = await new TestableWebActionTool(_browser.Object).RunStepsAsync(
            new WebActionStep("e-1", WebActionType.Fill, "Ada"), new WebActionStep("e-2"), new WebActionStep("e-3"));

        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.ElementNotFound);
        envelope["failedStep"]!.GetValue<int>().ShouldBe(2);
        envelope["stepsDone"]!.GetValue<int>().ShouldBe(1);
        envelope["stepsNotRun"]!.GetValue<int>().ShouldBe(1);
        envelope["changesSoFar"]!.GetValue<string>().ShouldContain("[Fill on e-1]");
    }

    [Fact]
    public async Task MoreStepsThanOneCallTakes_AreRefusedBeforeAnyIsRun()
    {
        var steps = Enumerable.Range(1, WebActionTool.MaxSteps + 1).Select(i => new WebActionStep($"e-{i}")).ToArray();

        var envelope = await new TestableWebActionTool(_browser.Object).RunStepsAsync(steps);

        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InvalidArgument);
        _browser.Verify(
            b => b.ActionAsync(It.IsAny<WebActionRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task APoint_ReachesTheBrowserAsAClickThere_AndHalfAPointIsRefused()
    {
        WebActionRequest? asked = null;
        _browser
            .Setup(b => b.ActionAsync(It.IsAny<WebActionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<WebActionRequest, CancellationToken>((request, _) => asked = request)
            .ReturnsAsync(new WebActionResult("s", WebActionStatus.Success, "https://a.test/", false, "[Click at 300,250]", null));
        var tool = new TestableWebActionTool(_browser.Object);

        await tool.RunAtAsync(300, 250);
        asked.ShouldNotBeNull().Point.ShouldBe(new PagePoint(300, 250));
        asked.Ref.ShouldBeNull();

        var half = await tool.RunAtAsync(300, null);
        half["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InvalidArgument);

        var both = await tool.RunAtAsync(300, 250, @ref: "e-1");
        both["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InvalidArgument);
    }

    private sealed class TestableWebActionTool(IWebBrowser browser) : WebActionTool(browser)
    {
        public async Task<JsonNode> RunAsync(
            string? @ref = "e-1",
            WebActionType action = WebActionType.Click,
            string? endRef = null) =>
            ToJson(await ExecuteAsync("s", @ref, action, null, endRef, false, false,
                CancellationToken.None));

        public async Task<JsonNode> RunAtAsync(int? x, int? y, string? @ref = null) =>
            ToJson(await ExecuteAsync("s", @ref, WebActionType.Click, null, null, false, false,
                CancellationToken.None, x, y));

        public async Task<JsonNode> DragAsync(
            string? @ref = null, (int? X, int? Y) from = default, string? endRef = null, (int? X, int? Y) to = default,
            WebActionType action = WebActionType.Drag) =>
            ToJson(await ExecuteAsync("s", @ref, action, null, endRef, false, false,
                CancellationToken.None, from.X, from.Y, to.X, to.Y));

        public async Task<WebActionToolResult> SeenAsync(params WebActionStep[] steps) =>
            await WithScreenshotAsync("s", steps.Length > 0
                ? await ExecuteStepsAsync("s", steps, CancellationToken.None)
                : await RunAsync(), CancellationToken.None);

        public Task<JsonNode> RunStepsAsync(params WebActionStep[] steps) =>
            ExecuteStepsAsync("s", steps, CancellationToken.None);
    }
}