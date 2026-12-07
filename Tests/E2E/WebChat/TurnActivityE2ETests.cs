using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// What a reply did before its answer is one foldable group above the answer, never bubbles: each tool
// call with its arguments and its answer. Read back after a reload, from the kept turn, the group is
// what streamed.
[Collection(WebChatE2ECollections.Approvals)]
[Trait("Category", "E2E")]
public class TurnActivityE2ETests(WebChatE2EFixture fixture)
{
    // A group is as wide as the screen says, never as its words: what it previews changes with every
    // chunk, and the group neither follows it nor jumps when the reply ends or the group is opened.
    [SkippableFact]
    public async Task AToolTurn_IsOneGroupAboveItsAnswer_AsWideAsTheScreenSays_AndAReloadDrawsTheSameGroup()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await page.SetViewportSizeAsync(1280, 900);
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);
        var topic = $"Activity {tag}";

        try
        {
            await HoldOnAnApprovalAsync(page, $"{topic}: {ToolDemand}");
            (await page.Locator(".approval-modal .tool-name").First.TextContentAsync()).ShouldNotBeNullOrEmpty();
            await Assertions.Expect(page.Locator(".turn-activity.live .activity-title"))
                .ToContainTextAsync("Running", new LocatorAssertionsToContainTextOptions { Timeout = 30_000 });
            var live = await ShareOfColumnAsync(page);
            await page.Locator(".btn-approve").ClickAsync();
            await IdleAsync(page);

            await Assertions.Expect(page.Locator(".turn-activity").Last.Locator(".activity-title")).ToHaveTextAsync("Used 1 tool");
            var done = await ShareOfColumnAsync(page);
            var streamed = await OpenedGroupAsync(page);
            var opened = await ShareOfColumnAsync(page);

            // The answer is a bubble of its own under the group; nothing the reply did is one.
            var said = await Conversation(page);
            var asked = said.FindIndex(line => line.StartsWith("user:") && line.Contains($"{topic}:"));
            said.Skip(asked + 1).ToList().ShouldSatisfyAllConditions(
                rest => rest.ShouldContain("activity: Used 1 tool"),
                rest => rest.Last().ShouldStartWith("assistant: Done"));

            // Once the turn is kept, its row's preview is the answer rather than the question.
            var row = page.Locator(".topic-item", new PageLocatorOptions { HasText = topic }).First;
            await Assertions.Expect(row.Locator(".topic-preview"))
                .ToHaveTextAsync(new Regex("Done"), new LocatorAssertionsToHaveTextOptions { Timeout = 60_000 });

            await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.NetworkIdle });
            await DismissApprovalOverlayAsync(page);
            await OpenTopicPastTheOverlayAsync(page, topic);
            await UserMessage(page, topic).First.WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });

            (await OpenedGroupAsync(page)).ShouldBe(streamed);

            await page.SetViewportSizeAsync(800, 900);
            var tablet = await ShareOfColumnAsync(page);
            await page.SetViewportSizeAsync(390, 844);
            var phone = await ShareOfColumnAsync(page);

            new[] { live, done, opened, tablet, phone }.ShouldBe([0.75, 0.75, 0.75, 0.85, 1.0], 0.005);
        }
        finally
        {
            await DrainPendingApprovalsAsync(page);
        }
    }

    // Three replies held on their call, one conversation each. A page opened while the reply waits (a
    // reload, another device) draws it as it stands: one live group with the call running, drawn once,
    // which its answer then completes. A page that drew a call and left the conversation mid-turn
    // (another conversation opened, a phone backgrounded, a reconnect) picks the reply up again from its
    // stream: the answer, written while it was away, completes the call it drew rather than leaving it
    // waiting. A call the person turned down ends the reply on it: the group shows the call declined, and
    // the line said in its place follows once the turn is kept.
    [SkippableFact]
    public async Task AHeldCall_ReloadedIsDrawnOnceAndAnswered_LeftAndCameBackToIsAnsweredWhereDrawn_AndTurnedDownIsDeclinedInItsGroup()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);
        var newChat = page.Locator("button[aria-label='New chat']:visible").First;

        try
        {
            var midway = $"Midway {tag}";
            await HoldOnAnApprovalAsync(page, $"{midway}: {ToolDemand}");
            await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.NetworkIdle });
            await OpenTopicPastTheOverlayAsync(page, midway);

            // The approval's overlay covers the page, so presses are dispatched on the controls.
            var group = page.Locator(".turn-activity.live");
            await Assertions.Expect(group).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 });
            await group.Locator(".activity-header").DispatchEventAsync("click");
            await Assertions.Expect(group.Locator(".tool-call")).ToHaveCountAsync(1);
            await Assertions.Expect(group.Locator(".tool-call")).ToHaveClassAsync(new Regex(@"\brunning\b"));
            await page.Locator(".btn-approve").ClickAsync();
            await IdleAsync(page);
            await DoneAsync(page, opened: true);

            var away = $"Away {tag}";
            await ClickThroughApprovalsAsync(page, newChat);
            await HoldOnAnApprovalAsync(page, $"{away}: {ToolDemand}");
            await Assertions.Expect(page.Locator(".turn-activity.live .activity-title"))
                .ToContainTextAsync("Running", new LocatorAssertionsToContainTextOptions { Timeout = 30_000 });
            await newChat.DispatchEventAsync("click");
            await Assertions.Expect(page.Locator(".turn-activity")).ToHaveCountAsync(0);
            await page.Locator(".btn-approve").ClickAsync();
            await OpenTopicPastTheOverlayAsync(page, away);
            await IdleAsync(page);
            await DoneAsync(page, opened: false);

            await ClickThroughApprovalsAsync(page, newChat);
            await HoldOnAnApprovalAsync(page, $"Declined {tag}: {ToolDemand}");
            await page.Locator(".btn-reject").ClickAsync();
            await IdleAsync(page);
            var declined = page.Locator(".turn-activity").Last;
            await Assertions.Expect(declined.Locator(".activity-title")).ToHaveTextAsync("Used 1 tool");
            await declined.Locator(".activity-header").ClickAsync();
            await Assertions.Expect(declined.Locator(".tool-call")).ToHaveClassAsync(new Regex(@"\bdeclined\b"));
            await Assertions.Expect(page.Locator(".chat-message.assistant .message-content").Last)
                .ToContainTextAsync("was not run: it was turned down", new LocatorAssertionsToContainTextOptions { Timeout = 60_000 });
        }
        finally
        {
            await DrainPendingApprovalsAsync(page);
        }
    }

    // A reply whose connection is cut under it (a phone's socket, dead when its page comes back) is not
    // over and nothing failed in it: its group stays live the whole way, nothing is said, and the answer
    // written after the page is live again completes the call where it was drawn.
    [SkippableFact]
    public async Task AReplyWhoseConnectionIsCut_StaysLive_SaysNothing_AndIsAnsweredWhereItWasDrawn()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        var hubSockets = new List<IWebSocketRoute>();
        await page.RouteWebSocketAsync(new Regex("/hubs/chat"), socket =>
        {
            socket.ConnectToServer();
            hubSockets.Add(socket);
        });
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);

        try
        {
            await HoldOnAnApprovalAsync(page, $"Cut {tag}: {ToolDemand}");
            await Assertions.Expect(page.Locator(".turn-activity.live .activity-title"))
                .ToContainTextAsync("Running", new LocatorAssertionsToContainTextOptions { Timeout = 30_000 });
            await page.EvaluateAsync(
                """
                () => {
                    window.cutWatch = { ended: false, said: [] };
                    new MutationObserver(() => {
                        if (!document.querySelector('.turn-activity.live')) window.cutWatch.ended = true;
                        document.querySelectorAll('.chat-message.error, .toast-item')
                            .forEach(node => window.cutWatch.said.push(node.innerText));
                    }).observe(document.body, { childList: true, subtree: true, attributes: true, characterData: true });
                }
                """);

            var open = hubSockets.Count;
            await hubSockets[^1].CloseAsync(new WebSocketRouteCloseOptions { Code = 1011, Reason = "cut" });

            // Live again on a connection of its own making, and the reply taken up on it: the call is
            // still the one drawn, still running.
            await Eventually.Until(() => hubSockets.Count > open, "the page opens a connection in place of the cut one");
            await Assertions.Expect(page.Locator(".connection-status.reconnecting, .connection-status.disconnected"))
                .ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 });
            await page.Locator(".approval-modal").WaitForAsync(new LocatorWaitForOptions { Timeout = 60_000 });
            await Assertions.Expect(page.Locator(".turn-activity.live .activity-title")).ToContainTextAsync("Running");
            var watch = await page.EvaluateAsync<System.Text.Json.JsonElement>("() => window.cutWatch");
            watch.GetProperty("said").EnumerateArray().Select(said => said.GetString()).ShouldBeEmpty();
            watch.GetProperty("ended").GetBoolean().ShouldBeFalse();

            await page.Locator(".btn-approve").ClickAsync();
            await IdleAsync(page);
            await DoneAsync(page, opened: false);
            await Assertions.Expect(page.Locator(".chat-message.error, .toast-item")).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator(".turn-activity")).ToHaveCountAsync(1);
            await Assertions.Expect(page.Locator(".activity-badge")).ToHaveCountAsync(0);
        }
        finally
        {
            await DrainPendingApprovalsAsync(page);
        }
    }

    // The open conversation's last group holds its one call, answered, and the reply ended on its answer.
    private static async Task DoneAsync(IPage page, bool opened)
    {
        var group = page.Locator(".turn-activity").Last;
        if (!opened)
        {
            await group.Locator(".activity-header").ClickAsync();
        }

        await Assertions.Expect(group.Locator(".tool-call")).ToHaveCountAsync(1);
        await Assertions.Expect(group.Locator(".tool-call")).ToHaveClassAsync(new Regex(@"\bdone\b"));
        (await Conversation(page)).Last().ShouldStartWith("assistant: Done");
    }

    // How much of the messages' column the last group takes. Layout widths, which no entrance animation moves.
    private static Task<double> ShareOfColumnAsync(IPage page) =>
        page.Locator(".turn-activity").Last.EvaluateAsync<double>(
            """
            group => {
                const column = group.parentElement;
                const style = getComputedStyle(column);
                return group.offsetWidth
                    / (column.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight));
            }
            """);

    // The last group opened, and its call opened: the call's name, arguments and answer as drawn.
    private static async Task<string> OpenedGroupAsync(IPage page)
    {
        var group = page.Locator(".turn-activity").Last;
        await Assertions.Expect(group.Locator(".activity-title")).ToHaveTextAsync("Used 1 tool");
        await group.Locator(".activity-header").ClickAsync();
        var call = group.Locator(".tool-call");
        await Assertions.Expect(call.Locator(".tool-call-name")).ToContainTextAsync("glob");
        await Assertions.Expect(call).ToHaveClassAsync(new Regex(@"\bdone\b"));
        await call.Locator(".tool-call-header").ClickAsync();
        await Assertions.Expect(call.Locator(".tool-args")).ToContainTextAsync("pattern");
        await Assertions.Expect(call.Locator(".tool-section").Last).Not.ToContainTextAsync("No answer");
        return await group.InnerTextAsync();
    }
}