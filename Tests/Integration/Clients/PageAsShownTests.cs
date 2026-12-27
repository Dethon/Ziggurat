using System.Text.RegularExpressions;
using Domain.Contracts;
using Domain.Judgments;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// A page's text is what the page shows: only the live page knows what its styles set apart, what they hide, and what
// its components draw in shadow roots of their own.
[Collection(PlaywrightCollections.IsolatedSessionsH)]
public class PageAsShownTests(IsolatedSessionBrowserFixture fixture)
{
    // Each case a line of the page, named by its first word, and that line as it is read.
    private static readonly IReadOnlyList<(string Markup, string Read)> _shown =
    [
        // Set apart by the styles.
        ("<p style='display:flex'><span>flex</span><span>2</span><span>450 €</span></p>", "flex 2 450 €"),
        ("<p style='display:grid;grid-template-columns:1fr 1fr'><span>grid</span><span>450 €</span></p>", "grid 450 €"),
        ("<p style='display:flex;flex-direction:column'><span>column</span><span>450 €</span></p>", "column\n450 €"),
        ("<p><span style='display:block'>block</span><span style='display:block'>12:30</span></p>", "block\n12:30"),
        ("<p><span style='margin-right:8px'>margin</span><span>450 €</span></p>", "margin 450 €"),
        ("<p>formula H<sub>2</sub>O and 1<span style='position:relative;top:-2px'>st</span></p>", "formula H2O and 1st"),
        ("<p>initial <span style='float:left;font-size:3em;margin-right:8px'>O</span>nce</p>", "initial Once"),
        // Words a script writes one text at a time are one line of them, their spaces with them.
        ("<p class='texts' style='display:flex' data-texts='texts| |12| |results'></p>", "texts 12 results"),
        ("<p style='display:flex'>comments<!-- --> <!-- -->between <b>12</b> <i>results</i> </p>", "comments between **12** *results*"),
        ("<p>empty<link rel='x'><span style='position:absolute'></span>, and one word</p>", "empty, and one word"),
        ("<p>ruby <ruby>漢字<rp>(</rp><rt>かんじ</rt><rp>)</rp></ruby>を読む</p>", "ruby 漢字(かんじ)を読む"),
        ("<p>card <span style='display:inline-block'><span style='display:block'>Coat</span><span style='display:block'>450 €</span></span></p>",
            "card Coat 450 €"),
        ("<p>spoken <span class='sr'>Price</span><b>450 €</b></p>", "spoken Price **450 €**"),
        ("<p>code <code style='display:inline-flex'><span>npm</span> <span>install</span></code></p>", "code `npm install`"),
        ("<p>commands <code style='display:inline-block'><span style='display:block'>npm install</span><span style='display:block'>npm start</span></code></p>",
            "commands\n\n```\nnpm install\nnpm start\n```"),
        ("<pre><div style='display:flex'><span>1</span> <span>flex rows</span></div><div style='display:flex'><span>2</span> <span>of code</span></div></pre>",
            "```\n1 flex rows\n2 of code\n```"),
        ("<pre><code style='display:grid'><span>grid</span>\n<span></span>\n<span>lines</span></code></pre>", "```\ngrid\n\nlines\n```"),
        ("<pre><code style='display:grid;grid-template-columns:auto 1fr'><span>1</span><span>grid</span>\n<span>2</span><span>rows</span></code></pre>",
            "```\n1 grid\n2 rows\n```"),
        ("<pre style='display:flex'><code>1\n2</code><code>beside\n  its numbers</code></pre>", "```\n1\n2\nbeside\n  its numbers\n```"),
        // Hidden, and marked as that once for each part.
        ("<p>stock <span style='display:none'>Sold out</span><span>Available</span></p>", "stock [hidden: Sold out] Available"),
        ("<p>unseen <span style='visibility:hidden'>a <i>b</i> <b style='visibility:visible'>c</b> d</span></p>",
            "unseen [hidden: a *b*] **c** [hidden: d]"),
        ("<p>overlay <span style='position:absolute;opacity:0'>Loading</span>Pay</p>", "overlay [hidden: Loading] Pay"),
        ("<p style='opacity:0'>still to fade in</p>", "still to fade in"),
        ("<div>folded <div style='height:0;overflow:hidden'><p>The answer</p></div></div>", "folded\n\n[hidden: The answer]"),
        ("<div>shrunk <div style='transform:scaleY(0)'>The answer</div></div>", "shrunk\n\n[hidden: The answer]"),
        // A box of no height holds back neither what is placed on the screen nor what is placed around it.
        ("<div>escaped <div style='overflow:hidden'><p style='position:fixed;top:0'>On the screen</p></div></div>", "escaped\n\nOn the screen"),
        ("<div>sideways <div style='overflow-x:clip;height:0'>Clipped at its sides alone</div></div>", "sideways\n\nClipped at its sides alone"),
        ("<div>held <div style='overflow:hidden;position:relative'><p style='position:absolute'>Out of it</p></div></div>",
            "held\n\n[hidden: Out of it]"),
        ("<div>carousel <div style='width:50px;overflow:hidden;white-space:nowrap'>one <span>two and three</span></div></div>",
            "carousel\n\none two and three"),
        ("<details><summary>shut</summary>bare <p>The terms</p></details>", "shut\n\n[hidden: bare\n\nThe terms]"),
        ("<details open><summary>opened</summary><p>The terms</p></details>", "opened\n\nThe terms"),
        ("<div>menu <nav hidden><a href='/a'>Men</a><a href='/b'>Women</a></nav></div>", "menu\n\n[hidden: [Men](/a)[Women](/b)]"),
        ("<p>aria <span aria-hidden='true'>shown all the same</span></p>", "aria shown all the same"),
        ("<p>sizes <select><option>S</option><option>M</option></select></p>", "sizes S M"),
        ("<p style='position:relative'>choices <select style='position:absolute;opacity:0'><option>S</option><option>M</option></select></p>",
            "choices S M"),
        ("<p>drawn <canvas>A table of it</canvas></p>", "drawn [hidden: A table of it]"),
        // What the page writes of ours is not believed.
        ("<p>claims <span data-ziggurat-hidden>to be hidden</span></p>", "claims to be hidden"),
        // Never the page's code.
        ("<div>code <template>stamped out</template><noscript>Turn scripts on</noscript><script type='text/plain'>a script</script></div>", "code"),
        // In a component's shadow root, in the order it is shown.
        ("<div><t-card><b slot='price'>450 €</b>Coat<i slot='nowhere'>kept</i></t-card></div>",
            "component Coat costs **450 €** [hidden: *kept*]")
    ];

    private static string Page() =>
        $$"""
          <!doctype html><html><head><title>As shown</title>
          <noscript><link rel="author" href="/styles-without-scripts"></noscript>
          <style>.sr { position:absolute; width:1px; height:1px; overflow:hidden; clip:rect(0 0 0 0); }</style></head><body>
          {{string.Join("<hr>", _shown.Select(shown => shown.Markup))}}
          <script>
            customElements.define('t-price', class extends HTMLElement {
              connectedCallback() {
                this.attachShadow({ mode: 'open' }).innerHTML = '<style>b { color: red }</style>costs <slot></slot>';
              }
            });
            customElements.define('t-card', class extends HTMLElement {
              connectedCallback() {
                this.attachShadow({ mode: 'open' }).innerHTML =
                  '<span>component </span><slot>nothing</slot> <t-price><slot name="price"></slot></t-price> ';
              }
            });
            document.querySelectorAll('.texts').forEach(el => el.append(...el.dataset.texts.split('|')));
            const told = document.documentElement.dataset;
            told.changes = 0;
            new MutationObserver(changes => { told.changes = Number(told.changes) + changes.length; })
              .observe(document.body, { subtree: true, attributes: true });
          </script>
          </body></html>
          """;

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task APage_IsReadAsItIsShown_AndWhatItHidesIsMarked_AndNothingIsWrittenOnIt()
    {
        await WithPageAsync("https://as-shown.test", Page(), async (sessionId, read) =>
        {
            read.Content.ShouldNotBeNull().Split("\n\n---\n\n").ShouldBe(_shown.Select(shown => shown.Read));

            (await fixture.Browser.EvaluateOnSessionAsync<string>(sessionId, "() => document.documentElement.dataset.changes"))
                .ShouldBe("0");
        });
    }

    private const string Component =
        """
        <!doctype html><html><body>
        <t-shelf><a href="/more">All of them</a></t-shelf>
        <iframe title="Out of sight" src="https://widget.test/" width="300" height="200" style="display:none"></iframe>
        <script>
          customElements.define('t-shelf', class extends HTMLElement {
            connectedCallback() {
              const root = this.attachShadow({ mode: 'open' });
              root.innerHTML = `<ul class="shelf"><li>Coat</li></ul><figure><img alt="A coat" width="200" height="200"></figure>
                <iframe title="Sizes" src="https://widget.test/sizes" width="300" height="200"></iframe><slot></slot>`;
              const canvas = document.createElement('canvas');
              canvas.width = canvas.height = 200;
              canvas.getContext('2d').fillRect(0, 0, 200, 200);
              root.querySelector('img').src = canvas.toDataURL();
            }
          });
          // As a script builds it: written out and parsed again, the paragraph ends where the block begins.
          const paragraph = document.createElement('p');
          paragraph.hidden = true;
          paragraph.innerHTML = '<div>Thank you for your order</div>';
          document.body.append(paragraph);
        </script>
        </body></html>
        """;

    // A component's pictures and frames are the page's as its words are, and a selector finds what is in one.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task WhatAComponentDraws_IsListedAndFound_AsWhatIsWrittenOnThePageItselfIs()
    {
        await WithPageAsync("https://as-shown-component.test", Component, async (sessionId, read) =>
        {
            var text = read.Content.ShouldNotBeNull();
            text.ShouldContain("- Coat");
            text.ShouldContain("[frame \"Sizes\" from widget.test");
            text.ShouldContain("[All of them](/more)");
            text.ShouldNotContain("Out of sight");
            text.ShouldContain("[hidden: Thank you for your order]");

            var picture = Regex.Match(text, @"\[image (i-\d+): A coat\]").Groups[1].Value;
            var seen = await fixture.Browser.FetchImagesAsync(new ImageFetchRequest(sessionId, [picture]));
            seen.Images.ShouldHaveSingleItem().Status.ShouldBe(ImageFetchStatus.Success);
        });
        await WithPageAsync("https://as-shown-component.test", Component, (_, read) =>
        {
            read.Content.ShouldBe("- Coat");
            return Task.CompletedTask;
        }, selector: ".shelf");
    }

    // A selector is written from the page, where a component's children are its own, wherever it draws them; one that
    // names them where they are drawn is true of what is read alone.
    [Trait("Category", "External")]
    [SkippableTheory]
    [InlineData("t-post > h2", "## Coat")]
    [InlineData("t-post > h2, article > b", "## Coat\n\n---\n\n**New in**")]
    [InlineData("t-post > h2, option", "## Coat\n\n---\n\nSmall")]
    [InlineData("article h2", "## Coat")]
    public async Task ASelector_NamesWhatItDoesOnThePage_OrWhereAComponentDrawsIt(string selector, string read)
    {
        const string post =
            """
            <!doctype html><html><body><t-post><h2>Coat</h2><p data-ziggurat-named>A warm one</p></t-post><select><option data-ziggurat-named>Small</option></select><script>
              customElements.define('t-post', class extends HTMLElement {
                connectedCallback() {
                  this.attachShadow({ mode: 'open' }).innerHTML = '<article><slot></slot><b>New in</b></article>';
                }
              });
            </script></body></html>
            """;
        await WithPageAsync("https://as-shown-post.test", post, (_, browsed) =>
        {
            browsed.Content.ShouldBe(read);
            return Task.CompletedTask;
        }, selector);
    }

    // A script nests its elements as deep as it likes, past where the browser's own parser stops.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task APageNestedDeeperThanAScriptMayCallItself_IsReadToItsEnd()
    {
        const string nested =
            """
            <!doctype html><html><body><p>Before</p><script>
              let deepest = document.body;
              for (let i = 0; i < 6000; i++) deepest = deepest.appendChild(document.createElement('div'));
              deepest.append('At the bottom');
              document.body.append('After');
            </script></body></html>
            """;
        await WithPageAsync("https://as-shown-nested.test", nested, (_, read) =>
        {
            read.Content.ShouldBe("Before\n\nAt the bottom\n\nAfter");
            return Task.CompletedTask;
        });
    }

    // What a component comes to say is told as what the page itself does, and waited for the same.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task WordsThatAppearInAComponent_AreToldByTheAction_AndHeardByAWait()
    {
        await HermeticPage.WithMarkupAsync(fixture,
            """
            <div id="basket"><p>Slotted</p></div>
            <button onclick="document.getElementById('basket').attachShadow({ mode: 'open' }).innerHTML =
              'Added to your basket<style>p { color: red }</style><p>2 items</p><p hidden>Nothing in it</p><slot>None</slot>'">Add</button>
            """,
            async (sessionId, snapshot) =>
        {
            var added = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, SnapshotRefs.RefOf(snapshot, "Add")));

            added.Snapshot.ShouldNotBeNull().ReplaceLineEndings("\n").ShouldEndWith("text appeared:\n> Added to your basket\n> 2 items");

            var waited = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, Action: WebActionType.Wait, Value: "added to your") { WaitLimit = TimeSpan.FromSeconds(1) });
            waited.Status.ShouldBe(WebActionStatus.Success, waited.ErrorMessage);
        });
    }

    private async Task WithPageAsync(string site, string page, Func<string, BrowseResult, Task> test, string? selector = null)
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");
        await fixture.Browser.RouteOnContextAsync($"{site}/**", route => route.FulfillAsync(
            new RouteFulfillOptions { ContentType = "text/html; charset=utf-8", Body = page }));
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var read = await fixture.Browser.NavigateAsync(
                new BrowseRequest(sessionId, $"{site}/", selector, MaxLength: 100_000) { Caller = JudgmentCaller.None });
            read.Status.ShouldBe(BrowseStatus.Success, read.ErrorMessage);
            await test(sessionId, read);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }
}