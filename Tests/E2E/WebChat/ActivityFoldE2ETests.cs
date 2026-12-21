using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// What a reply did and each call in it folded only from its line, and reasoning read whole only from
// under its last word: whoever had read to the other end scrolled all the way back to fold it. Each
// folds from both ends now, and a fold pressed from the far end leaves what is under it where it was, so the press does not
// throw the reader somewhere else in the conversation.
[Collection(WebChatE2ECollections.Approvals)]
[Trait("Category", "E2E")]
public class ActivityFoldE2ETests(WebChatE2EFixture fixture)
{
    // Tall on both sides of the group: the view has somewhere to move to, and is not following the end.
    private static string Tall(string tag) =>
        string.Join("\n\n", Enumerable.Range(1, 14).Select(line => $"Line {line} of a long answer {tag}."));

    private static string Demand(string tag) =>
        "IMPORTANT: You MUST call a tool right now. Use your file search/glob tool to find all files with pattern **/*. "
        + $"After the tool is called say '{Tall(tag)}'";

    [SkippableFact]
    public async Task AnOpenGroup_AndACallOpenInIt_FoldFromTheirEndsToo_AndWhatIsUnderEachStaysWhereItWas()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await page.SetViewportSizeAsync(1280, 700);
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);

        try
        {
            await HoldOnAnApprovalAsync(page, $"Folded {tag}: {Demand(tag)}");
            await page.Locator(".btn-approve").ClickAsync();
            await IdleAsync(page);

            var group = page.Locator(".turn-activity").Last;
            var header = group.Locator(":scope > .activity-header");
            var foot = group.Locator(":scope > .activity-fold");
            var answer = page.Locator(".message-wrapper.agent").Last;
            await Assertions.Expect(foot).ToHaveCountAsync(0);

            await ClickThroughApprovalsAsync(page, header);
            await Assertions.Expect(header).ToHaveAttributeAsync("aria-expanded", "true");
            await Assertions.Expect(foot).ToHaveTextAsync("Collapse");
            (await TopAsync(foot)).ShouldBeGreaterThan(await TopAsync(group.Locator(":scope > .activity-steps")));

            // A call opened in the group is a block of its own, with an answer as long as it likes.
            var call = group.Locator(":scope > .activity-steps > .activity-step > .step-body > .tool-call");
            var callHeader = call.Locator(":scope > .tool-call-header");
            var callFoot = call.Locator(":scope > .activity-fold");
            await Assertions.Expect(callFoot).ToHaveCountAsync(0);
            await ClickThroughApprovalsAsync(page, callHeader);
            await Assertions.Expect(callFoot).ToHaveTextAsync("Collapse");
            (await TopAsync(callFoot)).ShouldBeGreaterThanOrEqualTo(await BottomAsync(call.Locator(":scope > .tool-call-body")));

            var (callFootWas, groupFootWas) = await AtTheEndOfTheScreenAsync(callFoot, foot);
            await ClickThroughApprovalsAsync(page, callFoot);
            await Assertions.Expect(callHeader).ToHaveAttributeAsync("aria-expanded", "false");
            await Assertions.Expect(callFoot).ToHaveCountAsync(0);
            await PaintedAsync(page);
            (await TopAsync(foot)).ShouldBe(groupFootWas, 1.5);
            (await BottomAsync(callHeader)).ShouldBe(callFootWas, 3);
            await Assertions.Expect(callHeader).ToBeFocusedAsync();

            var (footWas, answerWas) = await AtTheEndOfTheScreenAsync(foot, answer);
            await ClickThroughApprovalsAsync(page, foot);

            await Assertions.Expect(header).ToHaveAttributeAsync("aria-expanded", "false");
            await Assertions.Expect(foot).ToHaveCountAsync(0);
            await PaintedAsync(page);
            // What was under the group has not moved, and the group's line is where its foot was pressed.
            (await TopAsync(answer)).ShouldBe(answerWas, 1.5);
            (await BottomAsync(header)).ShouldBe(footWas, 3);
            // The line pressed is gone: the group's own has the keyboard.
            await Assertions.Expect(header).ToBeFocusedAsync();
        }
        finally
        {
            await DrainPendingApprovalsAsync(page);
        }
    }

    // Reasoning read whole folds from over its first word as from under its last: pressed from the top
    // nothing above moves, pressed from the end what follows the reasoning stays where it was.
    [SkippableFact]
    public async Task ReasoningReadWhole_FoldsFromItsTopToo_AndFromItsEndLeavesWhatFollowsWhereItWas()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await page.SetViewportSizeAsync(1280, 700);
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);
        await PickEffortAsync(page, "high");

        try
        {
            await HoldOnAnApprovalAsync(page, $"Thought {tag}: Think at length. {Demand(tag)}");
            await page.Locator(".btn-approve").ClickAsync();
            await IdleAsync(page);

            var group = page.Locator(".turn-activity").Last;
            await ClickThroughApprovalsAsync(page, group.Locator(":scope > .activity-header"));
            var thought = group.Locator(":scope > .activity-steps > .activity-step.reasoning").First;
            var words = thought.Locator(".reasoning-text");
            var folds = thought.Locator(".step-more");
            var next = group.Locator(":scope > .activity-steps > .activity-step.tool").First;
            await Assertions.Expect(words).ToHaveClassAsync(new Regex(@"\bfolded\b"));
            await Assertions.Expect(folds).ToHaveTextAsync(["Show more"]);

            await ClickThroughApprovalsAsync(page, folds);
            await Assertions.Expect(words).Not.ToHaveClassAsync(new Regex(@"\bfolded\b"));
            await Assertions.Expect(folds).ToHaveTextAsync(["Show less", "Show less"]);
            (await BottomAsync(folds.First)).ShouldBeLessThanOrEqualTo(await TopAsync(words));
            (await TopAsync(folds.Last)).ShouldBeGreaterThanOrEqualTo(await BottomAsync(words));

            var topWas = await TopAsync(thought);
            await ClickThroughApprovalsAsync(page, folds.First);
            await Assertions.Expect(words).ToHaveClassAsync(new Regex(@"\bfolded\b"));
            await Assertions.Expect(folds).ToHaveTextAsync(["Show more"]);
            await PaintedAsync(page);
            (await TopAsync(thought)).ShouldBe(topWas, 1.5);
            // The control pressed is gone: the one that opens the reasoning again has the keyboard.
            await Assertions.Expect(folds).ToBeFocusedAsync();

            await ClickThroughApprovalsAsync(page, folds);
            await Assertions.Expect(folds).ToHaveCountAsync(2);
            var (_, nextWas) = await AtTheEndOfTheScreenAsync(folds.Last, next);
            await ClickThroughApprovalsAsync(page, folds.Last);
            await Assertions.Expect(words).ToHaveClassAsync(new Regex(@"\bfolded\b"));
            await PaintedAsync(page);
            (await TopAsync(next)).ShouldBe(nextWas, 1.5);
        }
        finally
        {
            await DrainPendingApprovalsAsync(page);
        }
    }

    // Reasoning is said only where an effort asks for it.
    private static async Task PickEffortAsync(IPage page, string effort)
    {
        const string chip = ".header .agent-config-trigger";
        await ClickThroughApprovalsAsync(page, page.Locator(chip));
        await page.Locator(".header .agent-config-select").SelectOptionAsync(effort);
        await Assertions.Expect(page.Locator(chip).Locator(".agent-config-summary"))
            .ToContainTextAsync(effort, new LocatorAssertionsToContainTextOptions { Timeout = 30_000 });
        await page.Locator(chip).ClickAsync();
        await Assertions.Expect(page.Locator(".header .agent-config-menu"))
            .ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 30_000 });
    }

    // The control brought to the screen's last line, as whoever read down to it has it, with where it and
    // what follows its block stand then. Read after a frame, so the scroll has been seen by the page.
    private static async Task<(double Bottom, double Below)> AtTheEndOfTheScreenAsync(ILocator control, ILocator below)
    {
        await control.EvaluateAsync("control => control.scrollIntoView({ block: 'end' })");
        await PaintedAsync(control.Page);
        return (await BottomAsync(control), await TopAsync(below));
    }

    // The view is moved as the frame a block folded in is laid out, before it is painted and after the
    // page has redrawn: a frame begun after the redraw has ended once the next one starts.
    private static Task PaintedAsync(IPage page) =>
        page.EvaluateAsync("() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)))");

    private static Task<double> TopAsync(ILocator of) => of.EvaluateAsync<double>("e => e.getBoundingClientRect().top");

    private static Task<double> BottomAsync(ILocator of) => of.EvaluateAsync<double>("e => e.getBoundingClientRect().bottom");
}