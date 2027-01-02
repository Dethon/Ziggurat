using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.Integration.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// What a reply did before its answer is one foldable group above the answer, never bubbles: each tool
// call with its arguments and its answer. Read again from the kept turn, by the person's other device,
// the group is what streamed.
[Collection(WebChatE2ECollections.Approvals)]
[Trait("Category", "E2E")]
public class TurnActivityE2ETests(WebChatE2EFixture fixture)
{
    // A group is as wide as the screen says, never as its words: what it previews changes with every
    // chunk, and the group neither follows it nor jumps when the reply ends or the group is opened.
    [SkippableFact]
    public async Task AToolTurn_IsOneGroupAboveItsAnswer_AsWideAsTheScreenSays_AndReadAgainIsTheSameGroup()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var topic = $"Activity {tag}";

        await StandingPage.RunAsync(fixture, async page =>
        {
            await HoldOnAnApprovalAsync(page, $"{topic}: {ToolDemand}");
            (await page.Locator(".approval-modal .tool-name").First.TextContentAsync()).ShouldNotBeNullOrEmpty();
            await RunningAsync(page);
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

            var other = await StandingPage.OnTheirOtherDeviceAsync(fixture, page, topic);
            (await OpenedGroupAsync(other)).ShouldBe(streamed);

            await page.SetViewportSizeAsync(800, 900);
            var tablet = await ShareOfColumnAsync(page);
            await page.SetViewportSizeAsync(390, 844);
            var phone = await ShareOfColumnAsync(page);

            new[] { live, done, opened, tablet, phone }.ShouldBe([0.75, 0.75, 0.75, 0.85, 1.0], 0.005);
        }, (1280, 900));
    }

    // What a reply says before it carries on stays under its line while it works - through the call that
    // followed it, where it used to fold away unread - and is a step of the group once the reply ends.
    [SkippableFact]
    public async Task WhatAReplySaysBeforeACall_StaysUnderItsLine_UntilTheReplyEnds()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];

        await StandingPage.RunAsync(fixture, async page =>
        {
            await HoldOnAnApprovalAsync(page, $"Said {tag}: First tell them 'Looking for the files {tag}'. {ToolDemand}");
            var live = page.Locator(".turn-activity.live");
            await RunningAsync(page);
            await Assertions.Expect(live.Locator(".activity-said")).ToHaveTextAsync($"Looking for the files {tag}");
            await Assertions.Expect(live.Locator(".activity-writing")).ToHaveCountAsync(0);

            await page.Locator(".btn-approve").ClickAsync();
            await IdleAsync(page);

            await Assertions.Expect(page.Locator(".activity-said")).ToHaveCountAsync(0);
            var group = page.Locator(".turn-activity").Last;
            await group.Locator(".activity-header").DispatchEventAsync("click");
            await Assertions.Expect(group.Locator(".activity-step.words")).ToHaveTextAsync($"Looking for the files {tag}");
            await Assertions.Expect(page.Locator(".chat-message.assistant .message-content").Last).ToContainTextAsync("Done");
        });
    }

    // What is done and what is left is in front of the person while the reply works, with nothing opened, and is one
    // line once it ends; read again on their other device, which holds the outline of the reply's calls, it is the same.
    [SkippableFact]
    public async Task TheToDoListAReplyKeeps_IsDrawnWhileItWorks_AndFoldsToALineOnceItEnds_AlsoReadAgain()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var topic = $"Listed {tag}";

        await StandingPage.RunAsync(fixture, async page =>
        {
            await HoldOnAnApprovalAsync(page, $"{topic}: You MUST keep a to-do list of 'model it {tag}', 'paint it {tag}'.");
            var live = page.Locator(".turn-activity.live .turn-todos");
            await Assertions.Expect(live.Locator(".todos-progress")).ToHaveTextAsync("0 of 2 done");
            await Assertions.Expect(live.Locator(".todo-item.now")).ToContainTextAsync($"model it {tag}");
            await Assertions.Expect(live.Locator(".todo-item.left")).ToContainTextAsync($"paint it {tag}");

            await page.Locator(".btn-approve").ClickAsync();
            await IdleAsync(page);

            await listIsDoneAsync(page);
            await listIsDoneAsync(await StandingPage.OnTheirOtherDeviceAsync(fixture, page, topic));
        });

        async Task listIsDoneAsync(IPage page)
        {
            var todos = page.Locator("#app .turn-activity .turn-todos");
            await Assertions.Expect(todos.Locator(".todos-progress"))
                .ToHaveTextAsync("2 of 2 done", new LocatorAssertionsToHaveTextOptions { Timeout = 60_000 });
            await Assertions.Expect(todos.Locator(".todo-item")).ToHaveCountAsync(0);
            await todos.Locator(".todos-header").DispatchEventAsync("click");
            await Assertions.Expect(todos.Locator(".todo-item.done"))
                .ToHaveTextAsync([new Regex($"model it {tag}"), new Regex($"paint it {tag}")]);
        }
    }

    // An error the reply goes on past ends nothing: it is a step of the reply's one group, where a bubble of
    // its own broke the group in two, and it is drawn where it was by a page loaded again while the reply is at
    // work, and by one that reads the kept reply.
    [SkippableFact]
    public async Task AnErrorTheReplyGoesOnPast_IsAStepOfItsGroup_AlsoAfterAReload_AndReadAgain()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var topic = $"Overloaded {Guid.NewGuid().ToString("N")[..4]}";

        await StandingPage.RunAsync(fixture, async page =>
        {
            await HoldOnAnApprovalAsync(page, $"{topic}: {ToolDemand}. Your answer fails after the call.");
            await RunningAsync(page);
            await StepsAreAsync(page, "running");
            await WebChatE2ETests.ReloadWebChatAsync(page);
            await OpenTopicPastTheOverlayAsync(page, topic);
            await StepsAreAsync(page, "running");

            await page.Locator(".btn-approve").ClickAsync();
            await IdleAsync(page);
            await StepsAreAsync(page, "done");
            (await Conversation(page)).Last().ShouldStartWith("assistant: Done");
            await StepsAreAsync(await StandingPage.OnTheirOtherDeviceAsync(fixture, page, topic), "done");
        });
    }

    // The conversation's one group holds the call and, after it, the error; nothing else tells of it.
    private static async Task StepsAreAsync(IPage page, string call)
    {
        var group = page.Locator("#app .turn-activity");
        await Assertions.Expect(group).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 });
        if (await group.GetAttributeAsync("class") is { } drawn && !drawn.Split(' ').Contains("open"))
        {
            await group.Locator(".activity-header").DispatchEventAsync("click");
        }

        await Assertions.Expect(group.Locator(".activity-step.tool .tool-call")).ToHaveClassAsync(new Regex($@"\b{call}\b"));
        await Assertions.Expect(group.Locator(".activity-step.tool + .activity-step.failed"))
            .ToContainTextAsync(FakeModelReplies.Overloaded);
        await Assertions.Expect(group.Locator(".activity-step.failed")).ToHaveCountAsync(1);
        await Assertions.Expect(page.Locator("#app .chat-message.error, .toast-item")).ToHaveCountAsync(0);
    }

    // A call that runs a worker is out for as long as the worker works: what the worker does is drawn
    // inside that call as it does it, and a page that reads the worker's kept run draws the same.
    [SkippableFact]
    public async Task ACallThatRunsAWorker_ShowsWhatTheWorkerDoes_AsItDoesIt_AndTheSameReadAgain()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var topic = $"Worker {tag}";

        await StandingPage.RunAsync(fixture, async page =>
        {
            await ClickThroughApprovalsAsync(page, page.Locator(".agent-seg", new PageLocatorOptions { HasText = "Delegating Agent" }));

            // The worker's own call is asked about, so the call that runs the worker stays out.
            await HoldOnAnApprovalAsync(page, $"{topic}: You MUST delegate to finder: {ToolDemand}");
            await RunningAsync(page);
            var run = await OpenedWorkerCallAsync(page.Locator(".turn-activity.live"));
            await Assertions.Expect(run).ToHaveClassAsync(new Regex(@"\brunning\b"));
            await Assertions.Expect(run.Locator(":scope > .tool-call-header .tool-call-doing")).ToContainTextAsync("Running");
            await Assertions.Expect(run.Locator(".worker-steps > .activity-step.reasoning")).ToHaveCountAsync(1);
            await Assertions.Expect(run.Locator(".worker-steps .tool-call")).ToHaveClassAsync(new Regex(@"\brunning\b"));

            await page.Locator(".btn-approve").ClickAsync();
            await IdleAsync(page);

            await Assertions.Expect(page.Locator(".chat-message.assistant .message-content").Last)
                .ToContainTextAsync("Done", new LocatorAssertionsToContainTextOptions { Timeout = 60_000 });
            var streamed = await WorkerStepsAsync(await OpenedWorkerCallAsync(page.Locator(".turn-activity").Last));
            streamed.ShouldContain(step => step.StartsWith("tool done") && step.Contains("glob"));
            streamed.Count(step => step.StartsWith("reasoning")).ShouldBeGreaterThan(0);

            var other = await StandingPage.OnTheirOtherDeviceAsync(fixture, page, topic);
            (await WorkerStepsAsync(await OpenedWorkerCallAsync(other.Locator(".turn-activity").Last))).ShouldBe(streamed);
        }, (1280, 900));
    }

    // The group's one call, the one that ran a worker, opened. Presses are dispatched: an approval's
    // overlay may cover the page.
    private static async Task<ILocator> OpenedWorkerCallAsync(ILocator group)
    {
        await Assertions.Expect(group).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 });
        if (!await group.Locator(":scope > .activity-steps").IsVisibleAsync())
        {
            await group.Locator(":scope > .activity-header").DispatchEventAsync("click");
        }

        var run = group.Locator(":scope > .activity-steps > .activity-step > .step-body > .tool-call");
        await Assertions.Expect(run).ToHaveCountAsync(1);
        if (!await run.Locator(":scope > .tool-call-body").IsVisibleAsync())
        {
            await run.Locator(":scope > .tool-call-header").DispatchEventAsync("click");
        }

        await Assertions.Expect(run.Locator(".worker-steps")).ToBeVisibleAsync();
        return run;
    }

    // What the worker did, as its call draws it: each step's kind, and a call's state and name.
    private static async Task<List<string>> WorkerStepsAsync(ILocator run) =>
        [.. await run.Locator(".worker-steps > .activity-step").EvaluateAllAsync<string[]>(
            """
            steps => steps.map(step => step.classList.contains('tool')
                ? 'tool ' + ['done', 'failed', 'declined', 'running', 'unanswered']
                      .find(state => step.querySelector('.tool-call').classList.contains(state))
                  + ' ' + step.querySelector('.tool-call-name').innerText.trim()
                : 'reasoning ' + (step.querySelector('.reasoning-text')?.innerText ?? '').trim())
            """)];

    // A reply whose connection is cut under it (a phone's socket, dead when its page comes back) is not
    // over and nothing failed in it: its group stays live the whole way, nothing is said, and the answer
    // written after the page is live again completes the call where it was drawn. What the page drew stays
    // the same elements throughout: taken off and drawn again, a bubble slides in a second time. Cut while it
    // writes its words, they stay where they are, never fewer, never a bubble of their own before the reply
    // ends, and go on growing once the page is live again.
    [SkippableFact]
    public async Task AReplyWhoseConnectionIsCut_StaysLiveAndSaysNothing_AndIsAnswered_OrGoesOnWriting_WhereItWasDrawn()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var (page, hubSockets) = await PageWithCuttableHubAsync();
        var stop = page.Locator("[data-testid=composer-cancel]");

        try
        {
            await HoldOnAnApprovalAsync(page, $"Cut {tag}: {ToolDemand}");
            await RunningAsync(page);

            await CutAndComeBackAsync(page, hubSockets);

            await page.Locator(".approval-modal").WaitForAsync(new LocatorWaitForOptions { Timeout = 60_000 });
            await Assertions.Expect(page.Locator(".turn-activity.live .activity-title")).ToContainTextAsync("Running");
            await NothingWasSeenOfTheCutAsync(page);

            await page.Locator(".btn-approve").ClickAsync();
            await IdleAsync(page);
            await DoneAsync(page, opened: false);
            await Assertions.Expect(page.Locator(".chat-message.error, .toast-item")).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator(".turn-activity")).ToHaveCountAsync(1);
            await Assertions.Expect(page.Locator(".activity-badge")).ToHaveCountAsync(0);

            await ClickThroughApprovalsAsync(page, page.Locator("button[aria-label='New chat']:visible").First);
            await Assertions.Expect(page.Locator(".turn-activity")).ToHaveCountAsync(0);
            await SendAsync(page, "Write a very long and detailed story about a lighthouse keeper. Do not call any tools.");
            var writing = page.Locator(".turn-activity.live .activity-writing .message-content");
            await writing.WaitForAsync(new LocatorWaitForOptions { Timeout = 120_000 });

            await CutAndComeBackAsync(page, hubSockets);

            var written = await page.EvaluateAsync<int>("() => window.cutWatch.written");
            await page.WaitForFunctionAsync(
                "written => (document.querySelector('.turn-activity.live .activity-writing')?.innerText.length ?? 0) > written",
                written, new PageWaitForFunctionOptions { Timeout = 60_000 });
            await NothingWasSeenOfTheCutAsync(page);
            await Assertions.Expect(page.Locator(".chat-message.assistant")).ToHaveCountAsync(0);
        }
        finally
        {
            if (await stop.IsVisibleAsync())
            {
                await stop.DispatchEventAsync("click");
            }

            await DrainPendingApprovalsAsync(page);
        }
    }

    private async Task<(IPage Page, ConcurrentQueue<IWebSocketRoute> HubSockets)> PageWithCuttableHubAsync()
    {
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        var hubSockets = new ConcurrentQueue<IWebSocketRoute>();
        await page.RouteWebSocketAsync(new Regex("/hubs/chat"), socket =>
        {
            socket.ConnectToServer();
            hubSockets.Enqueue(socket);
        });
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);
        return (page, hubSockets);
    }

    // Watches what the page draws from before the cut, cuts the hub's socket, and waits for the page to be
    // live on one of its own making.
    private static async Task CutAndComeBackAsync(IPage page, ConcurrentQueue<IWebSocketRoute> hubSockets)
    {
        await page.EvaluateAsync(
            """
            () => {
                const writing = () => document.querySelector('.turn-activity.live .activity-writing');
                const watch = window.cutWatch = {
                    group: document.querySelector('.turn-activity.live'),
                    asked: [...document.querySelectorAll('.chat-message.user')].at(-1),
                    wrote: writing(),
                    written: writing()?.innerText.length ?? 0,
                    ended: false, fewer: false, said: []
                };
                new MutationObserver(() => {
                    if (!document.querySelector('.turn-activity.live')) watch.ended = true;
                    if (watch.wrote && (writing()?.innerText.length ?? 0) < watch.written) watch.fewer = true;
                    document.querySelectorAll('.chat-message.error, .toast-item')
                        .forEach(node => watch.said.push(node.innerText));
                }).observe(document.body, { childList: true, subtree: true, attributes: true, characterData: true });
            }
            """);

        var open = hubSockets.Count;
        await CutAsync(hubSockets);
        await Eventually.Until(() => hubSockets.Count > open, "the page opens a connection in place of the cut one");
        await Assertions.Expect(page.Locator(".header .connection-status[data-connection=connected]"))
            .ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 });
    }

    private static async Task NothingWasSeenOfTheCutAsync(IPage page)
    {
        var watch = await page.EvaluateAsync<System.Text.Json.JsonElement>(
            """
            () => ({
                said: window.cutWatch.said, ended: window.cutWatch.ended, fewer: window.cutWatch.fewer,
                redrawn: ['group', 'asked', 'wrote'].filter(name => window.cutWatch[name] && !window.cutWatch[name].isConnected)
            })
            """);
        watch.GetProperty("said").EnumerateArray().Select(said => said.GetString()).ShouldBeEmpty();
        watch.GetProperty("redrawn").EnumerateArray().Select(node => node.GetString()).ShouldBeEmpty();
        watch.GetProperty("ended").GetBoolean().ShouldBeFalse();
        watch.GetProperty("fewer").GetBoolean().ShouldBeFalse();
    }

    // The reply's call is drawn. Its approval can be on screen first, over a group that says only that the
    // reply is at work: the group of its first step takes that one's place, folded whatever was opened.
    internal static Task RunningAsync(IPage page) =>
        Assertions.Expect(page.Locator(".turn-activity.live .activity-title"))
            .ToContainTextAsync("Running", new LocatorAssertionsToContainTextOptions { Timeout = 60_000 });

    // The open conversation's last group holds its one call, answered, and the reply ended on its answer.
    internal static async Task DoneAsync(IPage page, bool opened)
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