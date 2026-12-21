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
    private const string ShadowWidget =
        """
        <p>Outside</p>
        <cart-widget></cart-widget>
        <script>
          customElements.define('cart-widget', class extends HTMLElement {
            connectedCallback() {
              const root = this.attachShadow({ mode: 'open' });
              root.innerHTML = '<section><button>Add to cart</button><slot></slot></section>';
              root.querySelector('button').onclick = e => { e.target.textContent = 'In the cart'; };
            }
          });
        </script>
        """;

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AControlInsideAShadowRoot_IsListed_AndActedOn()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync(ShadowWidget, async (sessionId, snapshot) =>
        {
            var result = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, RefOf(snapshot, "Add to cart")));

            result.Status.ShouldBe(WebActionStatus.Success, result.ErrorMessage);
            result.Snapshot.ShouldNotBeNull().ShouldContain("In the cart");
        });
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task WhatAComponentIsHanded_IsListedWhereItsSlotShowsIt_Once()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync(
            ShadowWidget.Replace("<cart-widget></cart-widget>", "<cart-widget><a href=\"/terms\">Terms</a></cart-widget>"),
            (_, snapshot) =>
            {
                snapshot.Split("\"Terms\"").Length.ShouldBe(2, snapshot);
                snapshot.IndexOf("Add to cart", StringComparison.Ordinal)
                    .ShouldBeLessThan(snapshot.IndexOf("Terms", StringComparison.Ordinal));
                return Task.CompletedTask;
            });
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AnEditableElement_IsATextbox_ThatCanBeWrittenIn()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync(
            """<div contenteditable="true" aria-label="Message" style="min-height:2em;width:300px"><p><br></p></div>""",
            async (sessionId, snapshot) =>
            {
                var box = RefOf(snapshot, "Message");
                snapshot.ShouldContain($"textbox \"Message\" [ref={box}]");

                var result = await fixture.Browser.ActionAsync(
                    new WebActionRequest(sessionId, box, WebActionType.Fill, "Hola, llego a las ocho"));

                result.Status.ShouldBe(WebActionStatus.Success, result.ErrorMessage);
                result.Snapshot.ShouldNotBeNull()
                    .ShouldContain($"textbox \"Message\" [ref={box}]: Hola, llego a las ocho");
            });
    }

    private async Task WithPageAsync(string markup, Func<string, string, Task> test)
    {
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await HermeticPage.PrepareAsync(fixture.Browser, sessionId, "");
            // Parsed as a document fragment's markup never runs its scripts.
            await fixture.Browser.EvaluateOnSessionAsync<int>(sessionId,
                $$"""
                  () => {
                      document.body.append(document.createRange().createContextualFragment({{System.Text.Json.JsonSerializer.Serialize(markup)}}));
                      return document.body.offsetHeight;
                  }
                  """);
            var snapshot = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));
            await test(sessionId, snapshot.Snapshot.ShouldNotBeNull());
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }
}