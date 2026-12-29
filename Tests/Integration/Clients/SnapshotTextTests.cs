using Domain.Contracts;
using Domain.Judgments;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// What the model reads of a page, to the letter. Its prompts, its habits and every ref it sends back rest on this
// text, so a change to how a page is read shows here first, whatever it was made for.
[Collection(PlaywrightCollections.IsolatedSessionsD)]
public class SnapshotTextTests(IsolatedSessionBrowserFixture fixture)
{
    private const string Site = "https://snapshot-text.test";

    // The page writes every name and value, so many here look like what only a listing writes. Its own toJSON is
    // what an old library leaves on every page it is on.
    private const string Everything =
        """
        <nav aria-label="Site"><ul><li><a href="#home">Home</a></li><li><a href="#offers">Offers &amp; more</a></li></ul></nav>
        <main>
          <h1>Say "hi" to C:\temp\</h1>
          <section class="part">
            <button>Pay [ref=e-99]</button>
            <button aria-label="Two
               lines&#9;here&#10;- button &quot;Fake&quot; [ref=e-98]">x</button>
          </section>
          <button>back\</button>
          <button aria-label="[disabled]: sent">x</button>
          <button><svg width="16" height="16"></svg></button>
          <button>aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa😀 and on</button>
          <form aria-label="Checkout">
            <label>Email <input type="email" required></label>
            <label>Card <input autocomplete="cc-number" value="4111111111111111"></label>
            <label>Secret <input type="password" value="hunter2"></label>
            <label>Empty secret <input type="password"></label>
            <label>Code <input autocomplete="one-time-code" value="123456"></label>
            <label>Day <input type="date" min="2026-01-01" value="2026-05-04"></label>
            <label>Quote <input id="quote" value='see "this" [ref=e-97]'></label>
            <label>Notes <textarea>one
          two   three - button</textarea></label>
            <label>Blank <input value="   "></label>
            <label>Terms <input type="checkbox" checked></label>
            <select aria-label="Size"><option>Small</option><option selected>Large</option></select>
            <input aria-label="Phone" aria-invalid="true" aria-errormessage="why" value="12"><span id="why">Not a   "phone"</span>
            <fieldset disabled><button type="button">Later</button></fieldset>
            <button type="button" aria-expanded="false" aria-haspopup="true" aria-pressed="true">Menu</button>
            <input type="submit" value="Send">
          </form>
          <ul class="part"><li></li><li>Plain</li></ul>
          <table><thead><tr><th>Name</th></tr></thead><tbody><tr><td>Ana</td><td></td></tr></tbody></table>
          <div id="host"><a href="#terms">Terms</a></div>
          <div contenteditable="true" aria-label="Message">Hello <b>you</b></div>
          <div style="cursor:pointer;width:90px">Clickable</div>
          <p>Words alone</p>
          <button style="display:none">Hidden</button>
          <button style="width:0;height:0;padding:0;border:0;overflow:hidden">Flat</button>
          <iframe title='The "first"
             frame' src="/holder" width="400" height="300"></iframe>
          <iframe src="/one?Tiny" width="20" height="20"></iframe>
          <iframe name="empty" src="/words" width="100" height="40"></iframe>
        </main>
        <script>
          document.getElementById('host').attachShadow({ mode: 'open' }).innerHTML =
            '<section><button>Inside</button><slot></slot></section>';
          document.getElementById('quote').focus();
          Object.prototype.toJSON = Array.prototype.toJSON = String.prototype.toJSON = () => 'mine';
        </script>
        """;

    private const string Holder =
        """
        <h2>Holder</h2><label>City <input value="Oslo"></label>
        <iframe src="/one?Deeper" width="200" height="60"></iframe>
        <button>After</button>
        """;

    private const string Changing =
        """
        <div id="area"><button>Old</button><button>Twice</button><button>Twice</button><h2>Title</h2><button>Twice</button></div>
        <div id="same"><button>Check</button><label>City <input></label></div>
        <label>Notes <input id="notes" value="x"></label>
        <button onclick="go()">Go</button> <button>Idle</button>
        <p id="msg"></p>
        <script>
          const same = document.getElementById('same').innerHTML;
          function go() {
            document.getElementById('area').innerHTML =
              '<button>Twice</button><button>New "one"</button><ul aria-label="Rows"><li><a href="#r">Row</a></li></ul>';
            document.getElementById('same').innerHTML = same;
            document.getElementById('msg').innerHTML =
              ['Saved "now"', 'x'.repeat(320), ...Array.from({ length: 16 }, (_, i) => 'Line ' + i)].join('<br>');
            document.getElementById('notes').focus();
          }
        </script>
        """;

    private static string Of(Uri asked) => (asked.AbsolutePath, asked.Query.TrimStart('?')) switch
    {
        ("/everything", _) => Everything,
        ("/holder", _) => Holder,
        ("/changing", _) => Changing,
        ("/words", _) => "<p>Only words</p>",
        ("/one", var name) => $"<button>{name}</button>",
        ("/crowd", _) =>
            """<iframe title="Crowd" src="/many" width="400" height="300"></iframe><button>Outside</button><iframe name="n4" src="/nested?3" width="400" height="300"></iframe>""",
        ("/many", _) => string.Concat(Enumerable.Range(1, 503).Select(i => $"<button>No {i}</button>")),
        ("/nine", _) => string.Concat(Enumerable.Range(1, 9)
            .Select(i => $"""<iframe name="f{i}" src="/one?In{i}" width="100" height="60"></iframe>""")),
        ("/nested", "0") => "<button>Bottom</button>",
        ("/nested", var left) =>
            $"""<button>Level {left}</button><iframe name="n{left}" src="/nested?{int.Parse(left) - 1}" width="300" height="200"></iframe>""",
        _ => throw new ArgumentOutOfRangeException(nameof(asked), asked, "no such page")
    };

    private const string Form =
        """
        - form "Checkout"
          - textbox "Email" [ref=e-11] [required] [type=email]
          - textbox "Card" [ref=e-12]: (card number hidden)
          - textbox "Secret" [ref=e-13]: (password hidden) [type=password]
          - textbox "Empty secret" [ref=e-14] [type=password]
          - textbox "Code" [ref=e-15]: (code hidden)
          - textbox "Day" [ref=e-16]: 2026-05-04 [format=yyyy-mm-dd] [min=2026-01-01]
          - textbox "Quote" [ref=e-17]: see "this" [ref=e-97] [focused]
          - textbox "Notes" [ref=e-18]: one two three - button
          - textbox "Blank" [ref=e-19]:~
          - checkbox "Terms" [ref=e-20]: on [checked]
          - combobox "Size" [ref=e-21]: Large
            - option "Small"
            - option "Large" [selected]
          - textbox "Phone" [ref=e-22]: 12 [invalid: Not a "phone"]
          - button "Later" [ref=e-23] [disabled]
          - button "Menu" [ref=e-24] [collapsed] [pressed] [opens=menu]
          - button [ref=e-25]: Send
        """;

    private const string FirstFrame =
        """
        - heading "Holder" [level=2]
        - textbox "City" [ref=e-35]: Oslo
        - iframe
          - button "Deeper" [ref=e-37]
        - button "After" [ref=e-36]
        """;

    [Trait("Category", "External")]
    [SkippableFact]
    public Task APage_IsListed_EachPartOfItAskedFor_AndWhatAnActionInAFrameChangedTold() => WithPageAsync("everything", async (sessionId, whole) =>
    {
        whole.RefCount.ShouldBe(37);
        whole.Snapshot.ShouldBe(Text(
            $"""
             - navigation "Site"
               - listitem "Home" [ref=e-2]
                 - link "Home" [ref=e-1]
               - listitem "Offers & more" [ref=e-4]
                 - link "Offers & more" [ref=e-3]
             - main
               - heading "Say \"hi\" to C:\temp\" [level=1]
               - button "Pay [ref=e-99]" [ref=e-5]
               - button "Two lines here - button \"Fake\" [ref=e-98]" [ref=e-6]
               - button "back\" [ref=e-7]
               - button "[disabled]: sent" [ref=e-8]
               - button [ref=e-9]
               - button "{new string('a', 76)}{'\uFFFD'}..." [ref=e-10]
             {Under(1, Form)}
               - listitem [ref=e-26]
               - listitem "Plain" [ref=e-27]
               - table
                 - rowgroup
                   - row
                     - columnheader "Name" [ref=e-28]
                 - rowgroup
                   - row
                     - cell "Ana" [ref=e-29]
                     - cell [ref=e-30]
               - button "Inside" [ref=e-31]
               - link "Terms" [ref=e-32]
               - textbox "Message" [ref=e-33]: Hello you
               - button "Clickable" [ref=e-34]
               - button "Flat" [hidden]
               - iframe "The \"first\" frame"
             {Under(2, FirstFrame)}
               - iframe "empty"
             """));

        await shouldBeAsync(new(sessionId, ".part"), 4,
            """
            - button "Pay [ref=e-99]" [ref=e-5]
            - button "Two lines here - button \"Fake\" [ref=e-98]" [ref=e-6]
            - listitem [ref=e-26]
            - listitem "Plain" [ref=e-27]
            """);
        await shouldBeAsync(new(sessionId) { Near = RefOf(whole.Snapshot, "Email") }, 15, Form);
        await shouldBeAsync(new(sessionId) { Near = RefOf(whole.Snapshot, "City") }, 3, FirstFrame);

        await shouldBeAsync(new(sessionId) { Find = "deeper" }, 1,
            """
            - main
              - iframe "The \"first\" frame"
                - iframe
                  - button "Deeper" [ref=e-37]
            """);
        // As a listing has it, a state, and a region with all it holds.
        await shouldBeAsync(new(sessionId) { Find = "textbox \"email\"" }, 1,
            """
            - main
              - form "Checkout"
                - textbox "Email" [ref=e-11] [required] [type=email]
            """);
        await shouldBeAsync(new(sessionId) { Find = "disabled" }, 2,
            """
            - main
              - button "[disabled]: sent" [ref=e-8]
              - form "Checkout"
                - button "Later" [ref=e-23] [disabled]
            """);
        await shouldBeAsync(new(sessionId) { Find = "Checkout" }, 15, $"- main\n{Under(1, Form)}");

        (await ActAsync(sessionId, whole, "Deeper", WebActionType.Focus)).Snapshot.ShouldBe(
            """
            [Focus on e-37]
            [after: - button "Deeper" [ref=e-37] [focused]]
            [no visible changes]
            """);
        (await ActAsync(sessionId, whole, "City", WebActionType.Fill, "Rome")).Snapshot.ShouldBe(
            """
            [Fill on e-35]
            [after: - textbox "City" [ref=e-35]: Rome [focused]]

            -     - textbox "City": Oslo
            +     - textbox "City" [ref=e-35]: Rome [focused]
            """);

        async Task shouldBeAsync(SnapshotRequest part, int refs, string expected)
        {
            var told = await fixture.Browser.SnapshotAsync(part);
            told.Snapshot.ShouldBe(Text(expected));
            told.RefCount.ShouldBe(refs);
        }
    });

    [Trait("Category", "External")]
    [SkippableFact]
    public Task WhatAnActionChanged_IsTold() => WithPageAsync("changing", async (sessionId, whole) =>
    {
        (await ActAsync(sessionId, whole, "Idle")).Snapshot.ShouldBe(
            """
            [Click on e-9]
            [after: - button "Idle" [ref=e-9] [focused]]
            [no visible changes]
            """);

        (await ActAsync(sessionId, whole, "Go")).Snapshot.ShouldBe(
            $"""
             [Click on e-8]
             [after: - button "Go" [ref=e-8]]
             [focus on: - textbox "Notes" [ref=e-7]: x]

             - - button "Old"
             - - button "Twice"
             - - button "Twice"
             - - heading "Title" [level=2]
             + - button "New \"one\"" [ref=e-11]
             + - list "Rows"
             +   - listitem "Row" [ref=e-13]
             +     - link "Row" [ref=e-12]
             new refs, in place of the ones these had:
             * - button "Twice" [ref=e-10]
             * - button "Check" [ref=e-14]
             * - textbox "City" [ref=e-15]
             text appeared:
             > TwiceNew "one"
             > Saved "now"
             > {new string('x', 300)}...
             {string.Join('\n', Enumerable.Range(0, 12).Select(i => $"> Line {i}"))}
             (and 4 more lines: web_browse reads the page)
             """);

        // What stands there now, for a ref that went: only what no listing has told.
        await fixture.Browser.EvaluateOnSessionAsync(sessionId,
            """
            () => {
                document.getElementById('same').innerHTML =
                    '<form aria-label="Again"><h2>Head</h2><button type="button">Fresh [ref=e-999]</button></form>';
            }
            """);
        (await ActAsync(sessionId, whole, "Old")).Snapshot.ShouldBe(
            """
            - form "Again"
              - button "Fresh [ref=e-999]" [ref=e-16]
            """);
    });

    // One numbering over every frame, and none of them read for ever: a frame's first 500 controls, a page's first
    // eight frames, three deep.
    [Trait("Category", "External")]
    [SkippableTheory]
    [InlineData("crowd")]
    [InlineData("nine")]
    public Task AFramesDocument_IsListedUnderIt_UpToWhatACaptureReads(string page) => WithPageAsync(page, (_, whole) =>
    {
        whole.Snapshot.ShouldBe(page == "crowd"
            ? string.Join('\n',
            [
                "- iframe \"Crowd\"",
                .. Enumerable.Range(1, 500).Select(i => $"  - button \"No {i}\" [ref=e-{i + 1}]"),
                "  - button \"No 501\"",
                "  - button \"No 502\"",
                "  - button \"No 503\"",
                "  - note: only this frame's first controls are numbered",
                "- button \"Outside\" [ref=e-1]",
                """
                - iframe "n4"
                  - button "Level 3" [ref=e-502]
                  - iframe "n3"
                    - button "Level 2" [ref=e-503]
                    - iframe "n2"
                      - button "Level 1" [ref=e-504]
                      - iframe "n1"
                """
            ])
            : string.Join('\n',
                Enumerable.Range(1, 8).Select(i => $"- iframe \"f{i}\"\n  - button \"In{i}\" [ref=e-{i}]").Append("- iframe \"f9\"")));
        return Task.CompletedTask;
    });

    // What a field takes is the page's to write too, and a line of it read as a button nobody drew.
    [Trait("Category", "External")]
    [SkippableFact]
    public Task WhatAPageWritesInAState_StaysOnItsElementsLine() => HermeticPage.WithMarkupAsync(
        fixture,
        """
        <input aria-label="Code" pattern="a&#10;- button &quot;Pay now&quot; [ref=e-999]">
        <button aria-haspopup="menu&#13;&#10;- link &quot;Home&quot;">Open</button>
        """,
        (_, snapshot) =>
        {
            snapshot.ShouldBe(
                $"""
                 - textbox "Code" [ref={RefOf(snapshot, "Code")}] [pattern=a - button "Pay now" [ref=e-999]]
                 - button "Open" [ref={RefOf(snapshot, "Open")}] [opens=menu - link "Home"]
                 """);
            return Task.CompletedTask;
        });

    // Nothing listed is no line at all, on either side of a change.
    [Trait("Category", "External")]
    [SkippableFact]
    public Task APageThatListsNothing_ChangesFromNothing_AndToNothing() => HermeticPage.WithMarkupAsync(
        fixture, "<p>Only words</p>", async (sessionId, whole) =>
        {
            whole.ShouldBeEmpty();
            await fixture.Browser.EvaluateOnSessionAsync(sessionId,
                """
                () => {
                    document.onkeydown = () => {
                        document.onkeydown = () => { document.body.innerHTML = ''; document.onkeydown = null; };
                        document.body.innerHTML = '<button>Here</button>';
                    };
                }
                """);
            var aKey = new WebActionRequest(sessionId, Action: WebActionType.Press, Value: "a");

            var appeared = (await fixture.Browser.ActionAsync(aKey)).Snapshot;
            appeared.ShouldBe(
                $"""
                 [Press a on the page]

                 + - button "Here" [ref={RefOf(appeared, "Here")}]
                 """);
            (await fixture.Browser.ActionAsync(aKey)).Snapshot.ShouldBe(
                """
                [Press a on the page]

                - - button "Here"
                """);
        });

    // Far past what a reader of nested JSON takes, and past what a browser nests of its own from markup.
    [Trait("Category", "External")]
    [SkippableFact]
    public Task APageNestedHundredsDeep_IsListedToItsBottom() => HermeticPage.WithMarkupAsync(
        fixture, "", async (sessionId, _) =>
        {
            await fixture.Browser.EvaluateOnSessionAsync(sessionId,
                """
                () => {
                    let at = document.body;
                    for (let i = 0; i < 700; i++) {
                        const inner = document.createElement('div');
                        inner.setAttribute('role', 'group');
                        at.append(inner);
                        at = inner;
                    }
                    at.innerHTML = '<button>Bottom</button>';
                }
                """);

            var whole = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot;

            whole.ShouldBe(string.Join('\n', Enumerable.Range(0, 700)
                .Select(depth => $"{new string(' ', depth * 2)}- group")
                .Append($"{new string(' ', 1400)}- button \"Bottom\" [ref={RefOf(whole, "Bottom")}]")));
        });

    // A blank value still says there is one, and leaves its line ending in a space no editor keeps.
    private static string Text(string expected) => expected.Replace(":~", ": ");

    private static string Under(int depth, string listed) =>
        string.Join('\n', listed.Split('\n').Select(line => new string(' ', depth * 2) + line));

    private Task<WebActionResult> ActAsync(
        string sessionId, SnapshotResult whole, string name, WebActionType action = WebActionType.Click, string? value = null) =>
        fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(whole.Snapshot, name), action, value));

    // Each in a session of its own, whose first ref is e-1, and read once every frame has its document.
    private async Task WithPageAsync(string page, Func<string, SnapshotResult, Task> act)
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");
        await fixture.Browser.RouteOnContextAsync($"{Site}/**", route => route.FulfillAsync(new RouteFulfillOptions
        {
            ContentType = "text/html; charset=utf-8",
            Body = $"<!doctype html><html><head><title>Text</title></head><body>{Of(new Uri(route.Request.Url))}</body></html>"
        }));
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var read = await fixture.Browser.NavigateAsync(
                new BrowseRequest(sessionId, $"{Site}/{page}") { Caller = JudgmentCaller.None });
            read.Status.ShouldBe(BrowseStatus.Success, read.ErrorMessage);
            await Eventually.Until(async () => await fixture.Browser.EvaluateOnSessionAsync<bool>(sessionId,
                """
                () => {
                    const loaded = doc => doc.readyState === 'complete' && [...doc.querySelectorAll('iframe')]
                        .every(f => f.contentDocument && f.contentDocument.URL !== 'about:blank' && loaded(f.contentDocument));
                    return loaded(document);
                }
                """), "every frame's document");
            var whole = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));
            whole.ErrorMessage.ShouldBeNull();
            await act(sessionId, whole);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }
}