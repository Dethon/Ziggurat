using System.Text.RegularExpressions;
using Domain.Contracts;
using Domain.Judgments;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// The browser-dependent half of session-unique numbering: a real page restamped by a real second
// pass hands out numbers above everything the first pass issued, in both namespaces.
[Collection(PlaywrightCollections.IsolatedSessionsB)]
public partial class SessionUniqueRefTests(IsolatedSessionBrowserFixture fixture)
{
    // A ref is the element's for as long as its document stands: a second look at the page hands
    // back the numbers the first gave, and only what appeared since draws new ones, above every
    // number issued. In a month of production 47 of 58 failed actions named a ref a later
    // snapshot had renumbered while its element sat where it was.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ASecondSnapshot_KeepsEachElementsRef_AndNumbersWhatAppearedAboveThem()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await PrepareAsync(sessionId,
                """
                <button id="one">First</button>
                <button id="two">Second</button>
                """);

            var first = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));
            await fixture.Browser.EvaluateOnSessionAsync(sessionId,
                "() => { document.body.insertAdjacentHTML('afterbegin', '<button>Third</button>'); }");
            var second = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));

            var firstRef = RefOf(first.Snapshot!, "First");
            var secondRef = RefOf(first.Snapshot!, "Second");
            RefOf(second.Snapshot!, "First").ShouldBe(firstRef);
            RefOf(second.Snapshot!, "Second").ShouldBe(secondRef);
            // A number, once issued, is never issued to another element in the session.
            int.Parse(RefOf(second.Snapshot!, "Third")[2..]).ShouldBeGreaterThan(RefNumbers(first.Snapshot!).Max());
            second.RefCount.ShouldBe(3);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ARefFromBeforeALaterSnapshot_StillActsOnItsElement()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await PrepareAsync(sessionId,
                """
                <button id="one" onclick="this.textContent='Pressed'">First</button>
                <button id="two">Second</button>
                """);

            var first = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));
            await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));

            var acted = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, RefOf(first.Snapshot!, "First")));

            acted.Status.ShouldBe(WebActionStatus.Success, acted.ErrorMessage);
            acted.Snapshot.ShouldNotBeNull().ShouldContain("Pressed");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // A scoped look once wiped every ref on the page and numbered only its own region, so a ref
    // outside the scope died for a snapshot that never listed it.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AScopedSnapshot_LeavesTheRefsOutsideItsScopeActing()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await PrepareAsync(sessionId,
                """
                <button id="outside" onclick="this.textContent='Pressed'">Outside</button>
                <form id="region"><button type="button">Inside</button></form>
                """);

            var whole = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));
            var scoped = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId, "#region"));

            RefOf(scoped.Snapshot!, "Inside").ShouldBe(RefOf(whole.Snapshot!, "Inside"));
            var acted = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, RefOf(whole.Snapshot!, "Outside")));
            acted.Status.ShouldBe(WebActionStatus.Success, acted.ErrorMessage);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // A page that copies a stamped node copies its stamp with it (a carousel's clones, a row made
    // from the row above), and a ref naming two elements can act on neither.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ACopyOfAStampedElement_DrawsARefOfItsOwn()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await PrepareAsync(sessionId, """<button id="one">Row</button>""");

            var first = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));
            await fixture.Browser.EvaluateOnSessionAsync(sessionId,
                """
                () => {
                    const copy = document.getElementById('one').cloneNode(true);
                    copy.id = 'two';
                    copy.setAttribute('onclick', "this.textContent='Copy pressed'");
                    document.body.appendChild(copy);
                }
                """);
            var second = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));

            var refs = RefNumbers(second.Snapshot!);
            refs.Count.ShouldBe(2);
            refs.Distinct().Count().ShouldBe(2);
            refs.Min().ShouldBe(RefNumbers(first.Snapshot!).Single());
            var acted = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, $"e-{refs.Max()}"));
            acted.Status.ShouldBe(WebActionStatus.Success, acted.ErrorMessage);
            acted.Snapshot.ShouldNotBeNull().ShouldContain("Copy pressed");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // "The first in the document keeps the number" gave a row copied above its original the original's
    // ref: the one somebody was holding then pressed the copy.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ACopyPutBeforeItsOriginal_LeavesTheOriginalItsRef()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await PrepareAsync(sessionId, """<button id="one" onclick="this.textContent='Original pressed'">Row</button>""");

            var first = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));
            await fixture.Browser.EvaluateOnSessionAsync(sessionId,
                """
                () => {
                    const original = document.getElementById('one');
                    const copy = original.cloneNode(true);
                    copy.id = 'two';
                    copy.setAttribute('onclick', "this.textContent='Copy pressed'");
                    original.before(copy);
                }
                """);
            var second = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));

            RefNumbers(second.Snapshot!).Distinct().Count().ShouldBe(2);
            var held = RefNumbers(first.Snapshot!).Single();
            var acted = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, $"e-{held}"));
            acted.Status.ShouldBe(WebActionStatus.Success, acted.ErrorMessage);
            acted.Snapshot.ShouldNotBeNull().ShouldContain("Original pressed");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ASecondImageStamping_NumbersItsRefsAboveTheFirst()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            // The picture must actually load. An address that 404s renders at its declared size
            // only until the request fails; once it does, Firefox stops honouring the CSS box and
            // the element collapses to its alt text — under a hundred pixels, so the second pass
            // filters it out as furniture and erases the ref the first pass stamped. That made
            // this test fail on whether the 404 had come back yet. A data URI decodes instantly
            // and cannot fail.
            await PrepareAsync(sessionId,
                $"""<img id="pic" src="{OnePixelPngDataUri}" style="width:300px;height:300px" alt="A chart">""");
            await WaitForImageToLoadAsync(sessionId, "pic");

            await fixture.Browser.AnnotateImagesOnSessionAsync(sessionId);
            await fixture.Browser.AnnotateImagesOnSessionAsync(sessionId);

            // A fresh session's first pass stamps i-1; a second pass over the same one-picture
            // page must number above it, never reissue it. Observed through the contract: the
            // first number answers the superseded wall (renumbered, not reused) and the second
            // answers the picture.
            var fetched = await fixture.Browser.FetchImagesAsync(
                new ImageFetchRequest(sessionId, ["i-1", "i-2"]));

            fetched.Images.Count.ShouldBe(2);
            fetched.Images[0].Status.ShouldBe(ImageFetchStatus.RefSuperseded);
            fetched.Images[1].Status.ShouldBe(ImageFetchStatus.Success);
            fetched.Images[1].Label.ShouldBe("A chart");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // A one-pixel PNG, stretched by CSS to clear the size filter. Inline so the picture is present
    // the moment the markup is, with no request to lose.
    private const string OnePixelPngDataUri =
        "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    // The measurement reads the rendered box, so it must not run while the picture is still
    // arriving: a decoded image and an undecoded one are different sizes.
    private Task WaitForImageToLoadAsync(string sessionId, string elementId) =>
        fixture.Browser.EvaluateOnSessionAsync(
            sessionId,
            $$"""
              async () => {
                  const img = document.getElementById('{{elementId}}');
                  if (img.complete && img.naturalWidth > 0) return;
                  await new Promise(r => { img.onload = r; img.onerror = r; });
              }
              """);

    private async Task PrepareAsync(string sessionId, string markup)
    {
        // A page fulfilled here, not a live third party: the anchor to inject onto was example.com,
        // and under a loaded suite its navigation came back Error and failed whatever the case was
        // really asserting. Partial still counts, for a DOMContentLoaded that spends the 30s budget.
        var url = $"https://session-unique-{Guid.NewGuid():N}.test/";
        await fixture.Browser.RouteOnContextAsync(url, route => route.FulfillAsync(new RouteFulfillOptions
        {
            ContentType = "text/html",
            Body = "<!DOCTYPE html><html><head><title>anchor</title></head><body></body></html>"
        }));
        var nav = await fixture.Browser.NavigateAsync(new BrowseRequest(sessionId, url) { Caller = JudgmentCaller.None });
        nav.Status.ShouldBeOneOf([BrowseStatus.Success, BrowseStatus.Partial],
            $"the fulfilled anchor answered {nav.Status}: {nav.ErrorMessage} (title {nav.Title})");

        await fixture.Browser.EvaluateOnSessionAsync(
            sessionId,
            $"() => {{ document.body.innerHTML = {System.Text.Json.JsonSerializer.Serialize(markup)}; }}");
    }


    private static IReadOnlyList<int> RefNumbers(string snapshot) =>
        RefTagRegex().Matches(snapshot)
            .Select(m => int.Parse(m.Groups[1].Value))
            .ToList();

    [GeneratedRegex(@"\[ref=e-(\d+)\]")]
    private static partial Regex RefTagRegex();
}