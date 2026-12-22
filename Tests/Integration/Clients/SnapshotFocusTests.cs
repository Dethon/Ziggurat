using Domain.Contracts;
using Domain.Judgments;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// Where the keyboard is. A key pressed on the page goes to whatever holds it, and nothing said what that
// was: a Tab was a step in the dark, and a field a page moved to on its own looked like any other.
[Collection(PlaywrightCollections.IsolatedSessionsB)]
public class SnapshotFocusTests(IsolatedSessionBrowserFixture fixture)
{
    private const string Site = "https://focus-state.test";
    private const string Widget = "https://focus-state-widget.test";

    private const string Page =
        $$"""
          <!doctype html><html><head><title>Focus</title></head><body>
          <label>Name <input id="name"></label>
          <label>City <input id="city"></label>
          <button id="plain">Plain</button>
          <div id="host"></div>
          <iframe title="Card" src="{{Widget}}/" width="300" height="120"></iframe>
          <script>
            document.getElementById('host').attachShadow({ mode: 'open' }).innerHTML = '<input aria-label="Inside">';
          </script>
          </body></html>
          """;

    private static Task ServeAsync(IRoute route) => route.FulfillAsync(new RouteFulfillOptions
    {
        ContentType = "text/html",
        Body = new Uri(route.Request.Url).Host == "focus-state.test"
            ? Page
            : "<!doctype html><html><body><input aria-label=\"Card number\"></body></html>"
    });

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ASnapshot_MarksTheOneElementTheKeyboardIsOn_WhereverItSits()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync(async (sessionId, snapshot) =>
        {
            snapshot.ShouldNotContain("[focused]");

            // In a shadow root and in a frame as on the page; back on the page, the frame's field has it no more.
            foreach (var name in new[] { "Name", "Inside", "Card number", "City" })
            {
                var acted = await fixture.Browser.ActionAsync(
                    new WebActionRequest(sessionId, RefOf(snapshot, name), WebActionType.Focus));
                acted.Status.ShouldBe(WebActionStatus.Success, acted.ErrorMessage);

                var now = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot.ShouldNotBeNull();
                now.Split('\n').Where(line => line.Contains("[focused]"))
                    .ShouldHaveSingleItem(now).ShouldContain($"\"{name}\"");
            }

            // A look at one region of the page, the frame's own included, says the same.
            var near = await fixture.Browser.SnapshotAsync(
                new SnapshotRequest(sessionId) { Near = RefOf(snapshot, "Card number") });
            near.Snapshot.ShouldNotBeNull().ShouldNotContain("[focused]");
        });
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AnAnswer_SaysWhereTheKeyboardWent_AndAMoveAloneIsNoChangeOfThePage()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync(async (sessionId, snapshot) =>
        {
            var focused = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, RefOf(snapshot, "Name"), WebActionType.Focus));
            var answer = focused.Snapshot.ShouldNotBeNull();
            answer.ShouldContain("[focused]]");
            answer.ShouldContain("[no visible changes]");

            // Told once: the element acted on says it on its own line.
            answer.ShouldNotContain("[focus on:");

            var tabbed = (await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, Action: WebActionType.Press, Value: "Tab"))).Snapshot.ShouldNotBeNull();
            tabbed.ShouldContain("[no visible changes]");
            tabbed.ShouldContain($"[focus on: - textbox \"City\" [ref={RefOf(snapshot, "City")}]");

            // Where it already was is not told again.
            var hovered = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, RefOf(snapshot, "Plain"), WebActionType.Hover));
            hovered.Snapshot.ShouldNotBeNull().ShouldNotContain("[focus on:");
        });
    }

    private async Task WithPageAsync(Func<string, string, Task> act)
    {
        await fixture.Browser.RouteOnContextAsync($"{Site}/**", ServeAsync);
        await fixture.Browser.RouteOnContextAsync($"{Widget}/**", ServeAsync);
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await fixture.Browser.NavigateAsync(new BrowseRequest(sessionId, $"{Site}/") { Caller = JudgmentCaller.None });
            var snapshot = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot.ShouldNotBeNull();
            await act(sessionId, snapshot);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }
}