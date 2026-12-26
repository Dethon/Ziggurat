using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;

using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// The chat page itself, signed in: the welcome at rest, the composer's controls and spacing, a page that
// is its account, opened at a slug that is no space. None reads the household's name
// or agents, so they run apart from the Chat collection, which keeps the cases that do beside the
// settings page that changes them.
[Collection(WebChatE2ECollections.Page)]
[Trait("Category", "E2E")]
public class WebChatPageE2ETests(WebChatE2EFixture fixture)
{
    // One signed-in page asked everything it is at rest, since each page boots the whole app: its welcome,
    // its account, its composer empty and then with something to send, and the commands a slash offers. Opened at a slug that is none
    // of the household's spaces, which is nobody's space to show: the page opens the household's first
    // space instead, under the deployment's own name.
    [SkippableFact]
    public async Task APageAtRest_OnASlugThatIsNoSpace_IsTheFirstSpace_IsStill_IsItsAccount_DrawsItsComposersControlsEvenlyAsIcons_AndOffersItsCommandsByName()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var user = fixture.NextUserIndex();
        var page = await fixture.CreateSignedInPageAsync(user);
        await GotoWebChatAsync(page, fixture.DefaultSpaceUrl + "nowhere");

        await AssertTheWelcomeIsStillAsync(page);
        await SelectAgentAsync(page);
        await Assertions.Expect(page).ToHaveTitleAsync("Herfluffness' Assistants");
        await AssertItIsItsAccountAsync(page, user);

        // Selecting the agent pressed "+": the conversation not begun yet has its row in the rail, in
        // the place "No conversations yet" would say nothing is.
        await Assertions.Expect(page.Locator("[data-testid=new-conversation-row]")).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator(".no-topics")).ToHaveCountAsync(0);

        var field = page.Locator("textarea.chat-input");
        var attach = page.Locator("label.attach-button");
        await AssertDrawnAsAnIconAsync(attach);
        (await attach.GetAttributeAsync("title")).ShouldNotBeNullOrEmpty();
        // With nothing to send the voice button stands beside the field, the microphone after it.
        var voice = page.Locator("[data-testid=voice-mode]");
        await AssertDrawnAsAnIconAsync(voice);
        (await voice.GetAttributeAsync("aria-label")).ShouldNotBeNullOrEmpty();
        await Assertions.Expect(page.Locator("[data-testid=dictation-mic]")).ToBeVisibleAsync();
        await AssertComposerGapsMatchAsync(attach, field, voice);

        await field.FillAsync("something to send");

        // With something written the row is Send's alone: voice mode is for talking instead.
        var send = page.Locator("[data-testid=composer-send]");
        await Assertions.Expect(voice).ToBeHiddenAsync();
        await AssertComposerGapsMatchAsync(attach, field, send);

        // The field is as tall as what is written in it, to the pixel: a border left out of the
        // sum made every message, one line included, scroll by the border's width.
        (await field.EvaluateAsync<int>("el => el.scrollHeight - el.clientHeight")).ShouldBe(0);
        await field.FillAsync("one\ntwo\nthree");
        (await field.EvaluateAsync<int>("el => el.scrollHeight - el.clientHeight")).ShouldBe(0);

        // A message longer than the field scrolls inside a margin that does not scroll with it:
        // the words used to run under the rounded corners and stop flush against the edge.
        (await field.EvaluateAsync<int>("el => el.clientTop")).ShouldBeGreaterThanOrEqualTo(6);
        (await field.EvaluateAsync<int>("el => el.offsetHeight - el.clientHeight - el.clientTop"))
            .ShouldBeGreaterThanOrEqualTo(6);
        await AssertDrawnAsAnIconAsync(send);
        (await send.GetAttributeAsync("aria-label")).ShouldNotBeNullOrEmpty();

        await AssertASlashOffersTheCommandsAsync(page);
        await AssertEnterIsTheNewLineOnceTheKeyboardIsAPhonesAsync(page, field);
    }

    // A tablet taken off its keyboard while the page is open: Enter is asked of the device as it is, by the field
    // and by the app alike.
    private static async Task AssertEnterIsTheNewLineOnceTheKeyboardIsAPhonesAsync(IPage page, ILocator field)
    {
        await field.FillAsync("one");
        await page.EvaluateAsync(
            """
            () => {
              const asked = window.matchMedia.bind(window);
              window.matchMedia = query => query.includes('pointer: coarse') ? { matches: true } : asked(query);
            }
            """);

        await field.PressAsync("Enter");
        await field.PressSequentiallyAsync("two");

        await Assertions.Expect(field).ToHaveValueAsync("one\ntwo");
    }

    private static async Task AssertTheWelcomeIsStillAsync(IPage page)
    {
        // The welcome/empty-state screen is the idle foreground state (no conversation selected).
        // Any CSS animation that loops forever here keeps the browser compositor awake every frame,
        // pinning GPU usage even while the user is idle. The empty-state must declare no such animation.
        //
        // Scope strictly to the .empty-state subtree. Other infinite animations elsewhere on the page
        // are transient work-indicators, not idle decorations — e.g. the sidebar topic-streaming
        // indicator (.topic-streaming-indicator, 3 pulsing dots) which a stream resumed on load
        // (StreamResumeService) can render against the shared E2E server state polluted by sibling
        // tests. Those loop only while a stream is active and are not part of the idle foreground this
        // guard covers; a document-wide query made this assertion flake (intermittently saw 3).
        // Drawn once the app has booted and connected, which is the boot every first wait here gives
        // a minute (SelectAgentAsync): ten seconds ran out with a second suite beside this one.
        var emptyState = page.Locator(".empty-state");
        await emptyState.WaitForAsync(new LocatorWaitForOptions { Timeout = 60_000 });

        const string countPerpetualInEmptyState = @"() => {
            const root = document.querySelector('.empty-state');
            return root
                ? document.getAnimations().filter(a => a.playState === 'running'
                    && a.effect
                    && a.effect.getComputedTiming().iterations === Infinity
                    && a.effect.target
                    && root.contains(a.effect.target)).length
                : 0;
        }";

        var perpetualAnimations = await page.EvaluateAsync<int>(countPerpetualInEmptyState);

        // Self-diagnosing failure: report which animations loop and on which element. Only queried on
        // failure so a green run stays cheap.
        var offenders = perpetualAnimations == 0
            ? "[]"
            : await page.EvaluateAsync<string>(@"() => {
                const root = document.querySelector('.empty-state');
                const hits = root ? document.getAnimations().filter(a => a.playState === 'running'
                    && a.effect
                    && a.effect.getComputedTiming().iterations === Infinity
                    && a.effect.target
                    && root.contains(a.effect.target)) : [];
                return JSON.stringify(hits.map(a => ({
                    animationName: a.animationName,
                    tag: a.effect.target.tagName ? a.effect.target.tagName.toLowerCase() : '(pseudo)',
                    cls: (a.effect.target.getAttribute && a.effect.target.getAttribute('class')) || '(none)',
                    pseudo: a.effect.pseudoElement || null
                })));
            }");

        perpetualAnimations.ShouldBe(
            0,
            $"Idle .empty-state must declare no perpetually-looping animations, but found: {offenders}");
    }

    // Nobody is picked any more: a signed-in page is its account, named in the header from the
    // accounts service, and the configuration the page reads lists nobody.
    private async Task AssertItIsItsAccountAsync(IPage page, int user)
    {
        await Assertions.Expect(page.Locator(".signed-in-person"))
            .ToHaveAttributeAsync("title", WebChatE2EFixture.NameOf(user));
        (await page.Locator(".user-dropdown-menu, .avatar-button").CountAsync()).ShouldBe(0);

        var config = await page.APIRequest.GetAsync(new Uri(new Uri(fixture.WebChatUrl), "/api/config").ToString());
        config.Status.ShouldBe(200);
        var configured = JsonNode.Parse(await config.TextAsync())!.AsObject();
        configured.Select(p => p.Key).ShouldNotContain(key => key.Equals("users", StringComparison.OrdinalIgnoreCase));
    }

    // Attach, send and cancel are drawn for the same reason the microphone is: a text label beside
    // a row of icons reads as a different kind of control, and the platform's own "+" is neither
    // the weight nor the colour of the shapes next to it. Each still says what it is to a screen
    // reader, which the words used to do.
    private static async Task AssertDrawnAsAnIconAsync(ILocator control)
    {
        await Assertions.Expect(control.Locator("svg")).ToBeVisibleAsync();
        (await control.InnerTextAsync()).Trim().ShouldBeEmpty();
    }

    // The field sits between two icons and the eye reads it as centred between them, so the two
    // gaps have to be one gap. They were written in two places -- the row's own gap on one side of
    // the field, the wrapper holding attach and field on the other -- and drifted apart, leaving
    // the field closer to the clip than to the control opposite it.
    // A slash that starts the box is a command being written, and the commands are offered by name
    // above it. Enter and Tab write the offered word out and send nothing; the same key on the word
    // written out is the composer's own again. A pick with the pointer leaves the box the one being
    // typed in, or a phone would put its keyboard away between the pick and the send.
    private static async Task AssertASlashOffersTheCommandsAsync(IPage page)
    {
        var field = page.Locator("textarea.chat-input");
        var menu = page.Locator("[data-testid=command-menu]");
        var options = menu.Locator("[role=option]");

        await field.FillAsync("");
        await field.FocusAsync();
        await field.PressSequentiallyAsync("/");
        await Assertions.Expect(options).ToHaveCountAsync(1);
        await Assertions.Expect(options).ToContainTextAsync("/compact");
        (await options.Locator(".command-description").InnerTextAsync()).ShouldNotBeNullOrWhiteSpace();

        // Cancel and clear are the page's own controls, never words offered here.
        await Assertions.Expect(menu).Not.ToContainTextAsync("/cancel");
        await Assertions.Expect(menu).Not.ToContainTextAsync("/clear");

        await field.PressAsync("Enter");
        await Assertions.Expect(field).ToHaveValueAsync("/compact");
        await Assertions.Expect(menu).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator(".message-content")).ToHaveCountAsync(0);

        await field.FillAsync("/co");
        await field.PressAsync("Tab");
        await Assertions.Expect(field).ToHaveValueAsync("/compact");
        await Assertions.Expect(field).ToBeFocusedAsync();

        await field.FillAsync("/co");
        await ClickThroughApprovalsAsync(page, options);
        await Assertions.Expect(field).ToHaveValueAsync("/compact");
        await Assertions.Expect(field).ToBeFocusedAsync();

        // Put away, it stays away until the words change.
        await field.FillAsync("/co");
        await Assertions.Expect(menu).ToBeVisibleAsync();
        await field.PressAsync("Escape");
        await Assertions.Expect(menu).ToBeHiddenAsync();
        await field.PressSequentiallyAsync("m");
        await Assertions.Expect(menu).ToBeVisibleAsync();

        // A slash further in, or words after the command, are a message.
        await field.FillAsync("see /co");
        await Assertions.Expect(menu).ToBeHiddenAsync();
        await field.FillAsync("/compact this");
        await Assertions.Expect(menu).ToBeHiddenAsync();
    }

    private static async Task AssertComposerGapsMatchAsync(ILocator left, ILocator field, ILocator right)
    {
        // BoundingBoxAsync does not wait: it answers null for a control that is not on screen yet,
        // and the assertion then blames the gap rather than the render. The right-hand control is
        // the one that moves — the microphone holds that place until there is something to send and
        // the send button takes it over — so a measurement taken mid-swap reads one box from before
        // it and one from after.
        await Assertions.Expect(left).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15_000 });
        await Assertions.Expect(field).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15_000 });
        await Assertions.Expect(right).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15_000 });

        var leftBox = await left.BoundingBoxAsync();
        var fieldBox = await field.BoundingBoxAsync();
        var rightBox = await right.BoundingBoxAsync();

        leftBox.ShouldNotBeNull();
        fieldBox.ShouldNotBeNull();
        rightBox.ShouldNotBeNull();

        var before = fieldBox.X - (leftBox.X + leftBox.Width);
        var after = rightBox.X - (fieldBox.X + fieldBox.Width);

        after.ShouldBe(before, tolerance: 1);
    }
}