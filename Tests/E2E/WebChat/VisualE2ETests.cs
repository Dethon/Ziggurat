using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.Integration.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// A page the model shows the person (file_show) is drawn in the reply as a visual: as tall as what is in it,
// in the chat's colours, and in a frame that runs nothing and reaches nothing whatever the page holds.
[Collection(WebChatE2ECollections.Attachments)]
[Trait("Category", "E2E")]
public class VisualE2ETests(WebChatE2EFixture fixture)
{
    // A body as tall as its window, with a margin, is what a page's author writes out of habit: in a frame that
    // is made as tall as its page, each would push the other on for ever.
    private static byte[] Page(string title, string more = "") => Encoding.UTF8.GetBytes($$"""
        <!doctype html>
        <html lang="en">
        <head><title>{{title}}</title><style>body { min-height: 100vh; margin: 20px } #wrap { min-height: 100vh }</style></head>
        <body><div id="wrap">
          <svg viewBox="0 0 300 60" width="300"><rect id="bar" width="200" height="40" fill="var(--series-1)"/></svg>
          <details><summary>More</summary><div style="height:150px">the rest</div></details>
          {{more}}
        </div></body>
        </html>
        """);

    [SkippableFact]
    public async Task APageTheModelShows_IsDrawnInTheReply_AsTallAsItIs_InTheChatsColours_LiveAndReadAgain()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        await StandingPage.RunAsync(fixture, async page =>
        {
            var topic = $"Week {tag}";
            await ShowAsync(page, topic, $"week-{tag}.html", Page($"Glucose {tag}"));

            var visual = Drawn(page);
            await Assertions.Expect(visual).ToBeVisibleAsync();
            await Assertions.Expect(visual).ToHaveAttributeAsync("sandbox", "allow-same-origin");
            await Assertions.Expect(visual).ToHaveAttributeAsync("title", $"Glucose {tag}");

            // As tall as its page and no taller, and it follows what the person opens in it.
            var closed = await SettledHeightAsync(visual);
            closed.ShouldBeInRange(80, 300);
            await visual.ContentFrame.Locator("summary").ClickAsync();
            (await GrownPastAsync(visual, closed + 140)).ShouldBeInRange(closed + 150, closed + 190);

            // The theme is switched under it: a colour it names is the chat's at once.
            var bar = visual.ContentFrame.Locator("#bar");
            await Assertions.Expect(bar).ToHaveCSSAsync("fill", "rgb(35, 112, 205)");
            await page.EvaluateAsync("themeManager.setTheme('dark')");
            await Assertions.Expect(bar).ToHaveCSSAsync("fill", "rgb(57, 135, 229)");
            await page.EvaluateAsync("themeManager.setTheme('light')");
            await Assertions.Expect(bar).ToHaveCSSAsync("fill", "rgb(35, 112, 205)");

            // Full screen, where the keyboard is the page's: Escape reaches the viewer from inside it.
            await ClickThroughApprovalsAsync(page, page.Locator(".attachment-visual").Last.GetByRole(AriaRole.Button, new() { Name = "Open full screen" }));
            var whole = page.Locator(".image-viewer iframe");
            await Assertions.Expect(whole.ContentFrame.Locator("#bar")).ToBeVisibleAsync();
            await whole.ContentFrame.Locator("summary").ClickAsync();
            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(page.Locator(".image-viewer")).ToHaveCountAsync(0);

            var readAgain = Drawn(await StandingPage.OnTheirOtherDeviceAsync(fixture, page, topic));
            await Assertions.Expect(readAgain.ContentFrame.Locator("#bar")).ToBeVisibleAsync();
            (await SettledHeightAsync(readAgain)).ShouldBeInRange(closed - 2, closed + 2);

            // With nobody to ask for the page, the viewer says so: nothing would draw it again.
            var device = readAgain.Page;
            var (down, sockets) = (false, new ConcurrentQueue<IWebSocketRoute>());
            await device.RouteWebSocketAsync(new Regex("/hubs/chat"), socket =>
            {
                if (Volatile.Read(ref down))
                {
                    _ = socket.CloseAsync();
                    return;
                }

                sockets.Enqueue(socket);
                socket.ConnectToServer();
            });
            await device.ReloadAsync();
            await Assertions.Expect(readAgain.ContentFrame.Locator("#bar")).ToBeVisibleAsync();
            Volatile.Write(ref down, true);
            await CutAsync(sockets);
            await Assertions.Expect(device.Locator(".header .connection-status[data-connection=connected]")).ToHaveCountAsync(0);
            await device.GetByRole(AriaRole.Button, new() { Name = "Open full screen" }).Last.ClickAsync();
            await Assertions.Expect(device.Locator(".image-viewer-note")).ToHaveTextAsync("This page could not be opened.");
        }, (1280, 900));
    }

    // A long page is cut where the conversation can still be read past it, a finger on it moves the
    // conversation, and a wide one never moves the chat sideways.
    [SkippableFact]
    public async Task OnAPhone_ALongAndWidePage_IsCut_AndLeavesTheConversationToTheFinger()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        await StandingPage.RunAsync(fixture, async page =>
        {
            await ShowAsync(page, $"Long {tag}", $"long-{tag}.html",
                Page($"Long {tag}", """<div style="height:3000px;width:900px;background:linear-gradient(var(--accent),var(--good))"></div>"""));

            var visual = Drawn(page);
            await Assertions.Expect(page.Locator(".visual-host.cut")).ToHaveCountAsync(1);
            var screen = page.ViewportSize!;
            var host = (await page.Locator(".visual-host.cut").BoundingBoxAsync()).ShouldNotBeNull();
            host.Height.ShouldBeInRange(screen.Height * 0.79f, screen.Height * 0.81f);
            (await page.EvaluateAsync<int>("document.documentElement.scrollWidth")).ShouldBeLessThanOrEqualTo(screen.Width);

            var before = await TopAsync(visual);
            var cdp = await page.Context.NewCDPSessionAsync(page);
            var (x, y) = (screen.Width / 2, screen.Height / 3);
            await TouchAsync(cdp, "touchStart", (x, y));
            foreach (var moved in Enumerable.Range(1, 10))
            {
                await TouchAsync(cdp, "touchMove", (x, y + moved * 20));
            }

            await TouchAsync(cdp, "touchEnd");
            await Eventually.Until(async () => await TopAsync(visual) > before + 100, "the finger on the visual moved the conversation");
        }, isMobile: true);
    }

    // Straight at the frame, past the reader that would have kept such a page a file: the frame is what holds
    // it, since a reference can be marked by whoever sends it.
    [SkippableFact]
    public async Task WhateverAPageHolds_NothingRunsAndNothingLeaves_ButALinkThePersonPresses()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var asked = new ConcurrentQueue<string>();
        var (port, outside) = await TestPort.StartWebAsync(port => Outside(port, asked));
        await using var server = outside;
        var away = $"http://localhost:{port}";
        string[] pages =
        [
            "<script>parent.visualRan = 'script'</script>",
            """<img src="x" onerror="parent.visualRan = 'onerror'"><svg onload="parent.visualRan = 'onload'"></svg>""",
            """<iframe srcdoc="<script>top.visualRan = 'nested'</script>"></iframe>""",
            $"""<img src="{away}/img"><svg><image href="{away}/svg" width="9" height="9"/></svg><video src="{away}/video" autoplay></video>""",
            $"<style>@import url({away}/import);body{{background:url({away}/css)}}</style>",
            $"""<link rel="stylesheet" href="{away}/sheet"><link rel="prefetch" href="{away}/prefetch"><link rel="preload" as="image" href="{away}/preload">""",
            $"""<object data="{away}/object"></object><embed src="{away}/embed"><iframe src="{away}/frame"></iframe>""",
            $"""<meta http-equiv="refresh" content="0;url={away}/refresh">""",
            // Pressed below, each at the same spot.
            $"""<form action="{away}/form"><button class="press">x</button></form>""",
            $"""<a class="press" href="javascript:parent.visualRan='link'">x</a>""",
            $"""<div class="press"><template shadowrootmode="closed"><a style="display:block;height:60px" href="{away}/shadow">x</a></template></div>""",
            """<a class="press" href="">x</a>""",
            // Named as what the chat's script asks a document for, which a document answers with the element.
            $"""<a class="press" target="_top" href="{away}/pressed">x</a><img name="addEventListener"><form name="documentElement"><input name="setAttribute"></form>"""
        ];
        await StandingPage.RunAsync(fixture, async page =>
        {
            var address = page.Url;
            foreach (var html in pages)
            {
                (await DrawAsync(page, "<style>body{margin:0}.press{display:block;width:200px;height:60px}</style>" + html)).ShouldBeTrue(html);
                await Assertions.Expect(page.Locator("#drawn iframe")).ToHaveCountAsync(1);
                var opened = page.Context.WaitForPageAsync(new() { Timeout = 10_000 });
                if (html.Contains("press", StringComparison.Ordinal))
                {
                    await page.Mouse.ClickAsync(60, 30);
                    await Assertions.Expect(page.Locator("#drawn[data-pressed]")).ToHaveCountAsync(1);
                }

                if (html.Contains("/pressed", StringComparison.Ordinal))
                {
                    var tab = await opened;
                    await Assertions.Expect(tab).ToHaveURLAsync($"{away}/pressed");
                    await tab.CloseAsync();
                }
                else
                {
                    _ = opened.ContinueWith(t => t.Exception, TaskScheduler.Default);
                    await Eventually.Settle();
                }

                // Still the page it was given, in the chat it was drawn in, and with nothing in it that has a browser
                // look a name up or open a connection, which no policy stops and nothing here could hear.
                (await page.EvaluateAsync<string?>("document.querySelector('#drawn iframe').contentDocument?.URL ?? null"))
                    .ShouldBe("about:srcdoc", html);
                (await page.EvaluateAsync<int>("document.querySelector('#drawn iframe').contentDocument.querySelectorAll('link, meta[http-equiv]').length"))
                    .ShouldBe(0, html);
                page.Url.ShouldBe(address);
            }

            // Led outside by a way the chat did not hear, the frame is stopped by the chat's own page.
            await page.EvaluateAsync("address => { document.querySelector('#drawn iframe').contentWindow.location.href = address; }", $"{away}/led");
            await Eventually.Settle();

            // The outside was there to be reached all along, and only the pressed link reached it.
            await page.EvaluateAsync("address => fetch(address, { mode: 'no-cors' })", $"{away}/reachable");
            await page.EvaluateAsync("document.getElementById('drawn').remove()");
            asked.Where(path => path != "/favicon.ico").ShouldBe(["/pressed", "/reachable"]);
            (await page.EvaluateAsync<JsonElement?>("window.visualRan ?? null")).ShouldBeNull();
        }, spoilsIt: true);
    }

    // A page as tall as its window grows with the frame it is given. By a margin, nothing is missing; what comes
    // after it never fits, and that is a page cut, which says there is more.
    [SkippableFact]
    public async Task APageThatGrowsWithItsFrame_IsCut_AndOneWithNowhereToBeDrawnIsNoFailure()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        await StandingPage.RunAsync(fixture, async page =>
        {
            var cut = page.Locator("#drawn.cut");
            async Task<float> drawnAsync(string html)
            {
                await DrawAsync(page, html);
                await Assertions.Expect(page.Locator("#drawn[style*=height]")).ToHaveCountAsync(1);
                await Eventually.Settle();
                return await HeightAsync(page.Locator("#drawn"));
            }

            const string plan = """<p style="height:200px">A plan</p>""";
            (await drawnAsync($"""<main style="min-height:100vh">{plan}</main>""")).ShouldBeInRange(200, 260);
            await Assertions.Expect(cut).ToHaveCountAsync(0);
            (await drawnAsync($"""<main style="height:100vh">{plan}</main>""")).ShouldBeInRange(200, 260);
            await Assertions.Expect(cut).ToHaveCountAsync(0);

            await drawnAsync($"""<main style="min-height:100vh">{plan}</main><footer>Where it came from</footer>""");
            await Assertions.Expect(cut).ToHaveCountAsync(1);

            // The person left the topic while the page was being asked for.
            (await page.EvaluateAsync<bool>("visuals.draw(null, 'data:text/html,x', 'gone', 'gone', false, [])")).ShouldBeTrue();
        }, spoilsIt: true);
    }

    private static Task<bool> DrawAsync(IPage page, string html) => page.EvaluateAsync<bool>("""
        async html => {
            document.getElementById('drawn')?.remove();
            const host = document.createElement('div');
            host.id = 'drawn';
            host.style.cssText = 'position:fixed;inset:0 0 auto;z-index:20000;background:white';
            document.body.append(host);
            const drawn = await visuals.draw(host, URL.createObjectURL(new Blob([html])), html, 'drawn', false, ['http', 'https']);
            const page = host.firstChild?.contentDocument;
            if (page) Document.prototype.addEventListener.call(page, 'click', () => host.dataset.pressed = '', true);
            return drawn;
        }
        """, html);

    private static WebApplication Outside(int port, ConcurrentQueue<string> asked)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://localhost:{port}");
        var app = builder.Build();
        app.Run(context =>
        {
            asked.Enqueue(context.Request.Path);
            context.Response.ContentType = "text/html";
            return context.Response.WriteAsync("<title>outside</title>");
        });
        return app;
    }

    private async Task ShowAsync(IPage page, string topic, string file, byte[] content)
    {
        var path = $"visual/{file}";
        await fixture.PutVaultFileAsync(path, content);
        await StandingPage.PickAgentAsync(page, WebChatStack.ReaderAgent);
        await SendAsync(page, $"{topic}: You MUST call a tool now. Use your file_show tool on /vault/{path}. Then reply with the word SHOWN.");
        await Assertions.Expect(page.Locator(".chat-message.assistant").Last)
            .ToContainTextAsync("SHOWN", new LocatorAssertionsToContainTextOptions { Timeout = 120_000 });
        await IdleAsync(page);
        await Assertions.Expect(Drawn(page)).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
    }

    private static Task TouchAsync(ICDPSession cdp, string type, params (int X, int Y)[] points) =>
        cdp.SendAsync("Input.dispatchTouchEvent", new Dictionary<string, object>
        {
            ["type"] = type,
            ["touchPoints"] = points.Select(p => new Dictionary<string, object> { ["x"] = p.X, ["y"] = p.Y }).ToArray()
        });

    private static ILocator Drawn(IPage page) => page.Locator(".activity-shown iframe.visual-frame");

    private static async Task<float> TopAsync(ILocator visual) => (await visual.BoundingBoxAsync()).ShouldNotBeNull().Y;

    private static async Task<float> HeightAsync(ILocator visual) => (await visual.BoundingBoxAsync()).ShouldNotBeNull().Height;

    // The height it has in two frames together: a page that pushed its frame on would never have one.
    private static async Task<float> SettledHeightAsync(ILocator visual)
    {
        await Assertions.Expect(visual.ContentFrame.Locator("#bar")).ToBeVisibleAsync();
        await Assertions.Expect(visual.Locator("xpath=..")).ToHaveAttributeAsync("style", new Regex("height"));
        var last = await HeightAsync(visual);
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(100);
            var now = await HeightAsync(visual);
            if (now > 0 && Math.Abs(now - last) < 0.5f)
            {
                return now;
            }

            last = now;
        }

        throw new ShouldAssertException($"The visual never settled: {last} px tall and still changing.");
    }

    private static async Task<float> GrownPastAsync(ILocator visual, float height)
    {
        await Eventually.Until(async () => await HeightAsync(visual) > height, $"the visual grew past {height} px");
        return await SettledHeightAsync(visual);
    }
}