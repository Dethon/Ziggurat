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
}