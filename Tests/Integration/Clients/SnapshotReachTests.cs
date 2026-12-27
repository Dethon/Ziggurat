using Domain.Contracts;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// What a snapshot reaches. The tree was walked by an element's own children and listed only what
// has a role, so a control inside a web component's shadow root and a rich-text box (an element
// made editable, with no role of its own) were on screen and in no snapshot: nothing could press
// the one or write in the other.
[Collection(PlaywrightCollections.IsolatedSessionsD)]
public class SnapshotReachTests(IsolatedSessionBrowserFixture fixture)
{
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task WhatAComponentShows_AndAnEditableElement_AreListed_AndActedOn() =>
        await HermeticPage.WithMarkupAsync(
            fixture,
            """
            <p>Outside</p>
            <div id="widget"><a href="/terms">Terms</a></div>
            <div contenteditable="true" aria-label="Message" style="min-height:2em;width:300px"><p><br></p></div>
            """,
            async (sessionId, _) =>
            {
                await fixture.Browser.EvaluateOnSessionAsync<int>(sessionId,
                    """
                    () => {
                        const root = document.getElementById('widget').attachShadow({ mode: 'open' });
                        root.innerHTML = '<section><button>Add to cart</button><slot></slot></section>';
                        root.querySelector('button').onclick = e => { e.target.textContent = 'In the cart'; };
                        return document.body.offsetHeight;
                    }
                    """);
                var snapshot = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot.ShouldNotBeNull();

                // What a component is handed is listed where its slot shows it, once.
                snapshot.Split("\"Terms\"").Length.ShouldBe(2, snapshot);
                snapshot.IndexOf("Add to cart", StringComparison.Ordinal)
                    .ShouldBeLessThan(snapshot.IndexOf("Terms", StringComparison.Ordinal));

                var added = await fixture.Browser.ActionAsync(
                    new WebActionRequest(sessionId, RefOf(snapshot, "Add to cart")));
                added.Status.ShouldBe(WebActionStatus.Success, added.ErrorMessage);
                added.Snapshot.ShouldNotBeNull().ShouldContain("In the cart");

                var box = RefOf(snapshot, "Message");
                snapshot.ShouldContain($"textbox \"Message\" [ref={box}]");
                var written = await fixture.Browser.ActionAsync(
                    new WebActionRequest(sessionId, box, WebActionType.Fill, "Hola, llego a las ocho"));
                written.Status.ShouldBe(WebActionStatus.Success, written.ErrorMessage);
                written.Snapshot.ShouldNotBeNull()
                    .ShouldContain($"textbox \"Message\" [ref={box}]: Hola, llego a las ocho");
            });

    // Each case a control of the page, named by the first word of its case, and whether the page holds it without showing it.
    private static readonly IReadOnlyList<(string Name, bool Hidden, string Markup)> _held =
    [
        ("plain", false, "<button>plain</button>"),
        ("folded", true, "<div style='height:0;overflow:hidden'><button>folded</button></div>"),
        ("unfolded", false, "<div style='height:40px;overflow:hidden'><button>unfolded</button></div>"),
        ("escaped", false, "<div style='height:0;overflow:hidden'><button style='position:fixed;top:0'>escaped</button></div>"),
        ("faded", true, "<div style='position:absolute;opacity:0'><button>faded</button></div>"),
        ("fading", false, "<div style='opacity:0'><button>fading</button></div>"),
        ("shown", false, "<div style='visibility:hidden'>unseen <button style='visibility:visible'>shown</button></div>"),
        // Drawn by what stands in its place, a box to tick is what its person ticks, however it is put out of sight.
        ("ticked", false, "<label style='position:relative'><input type='checkbox' aria-label='ticked' style='position:absolute;opacity:0'>&#x2610; Yes</label>"),
        ("picked", false, "<div style='position:relative'><select aria-label='picked' style='position:absolute;opacity:0'><option>S</option></select>S</div>"),
        ("offered", true, "<div style='position:absolute;opacity:0'><input type='checkbox' aria-label='offered'></div>")
    ];

    // A control in a section that is shut was listed as one that can be pressed. As a browse marks the words in it, with the
    // ref it has once the section is open.
    [SkippableFact]
    public async Task AControlThePageHoldsButDoesNotShow_IsListedAsHidden_UnderTheRefItKeeps()
    {
        await HermeticPage.WithMarkupAsync(fixture, string.Join("<hr>", _held.Select(held => held.Markup)), async (sessionId, snapshot) =>
        {
            string lineOf(string listing, string name) =>
                listing.Split('\n').Where(line => line.Contains($"\"{name}\" [ref=")).ShouldHaveSingleItem(listing);
            _held.Select(held => (held.Name, Hidden: lineOf(snapshot, held.Name).Contains("[hidden]")))
                .ShouldBe(_held.Select(held => (held.Name, held.Hidden)));

            var alone = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId, "button"));
            lineOf(alone.Snapshot.ShouldNotBeNull(), "folded").Trim().ShouldBe(lineOf(snapshot, "folded").Trim());

            await fixture.Browser.EvaluateOnSessionAsync(sessionId, "() => { document.querySelector('div').style.height = 'auto'; }");
            var opened = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));
            lineOf(opened.Snapshot.ShouldNotBeNull(), "folded").ShouldBe(lineOf(snapshot, "folded").Replace(" [hidden]", ""));
        });
    }
}