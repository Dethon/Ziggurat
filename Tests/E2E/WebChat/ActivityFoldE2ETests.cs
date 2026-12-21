using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// What a reply did folded only from its line, and reasoning read whole only from under its last word:
// whoever had read to the other end scrolled all the way back to fold it. Each folds from both ends
// now, and a fold pressed from the far end leaves what is under it where it was, so the press does not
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
    public async Task AnOpenGroup_FoldsFromItsEndToo_AndWhatIsUnderItStaysWhereItWas()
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

            var (footWas, answerWas) = await AtTheEndOfTheScreenAsync(foot, answer);
            await ClickThroughApprovalsAsync(page, foot);

            await Assertions.Expect(header).ToHaveAttributeAsync("aria-expanded", "false");
            await Assertions.Expect(foot).ToHaveCountAsync(0);
            await PaintedAsync(page);
            // What was under the group has not moved, and the group's line is where its foot was pressed.
            (await TopAsync(answer)).ShouldBe(answerWas, 1.5);
            (await BottomAsync(header)).ShouldBe(footWas, 3);
        }
        finally
        {
            await DrainPendingApprovalsAsync(page);
        }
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