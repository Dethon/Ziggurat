using System.Text.RegularExpressions;
using Domain.Contracts;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// The browser-dependent half of session-unique numbering: a real page restamped by a real second
// pass hands out numbers above everything the first pass issued, in both namespaces.
[Collection(PlaywrightCollections.IsolatedSessionsF)]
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
        await HermeticPage.WithMarkupAsync(fixture,
                """
                <button id="one">First</button>
                <button id="two">Second</button>
                """,
            async (sessionId, first) =>
        {
            await fixture.Browser.EvaluateOnSessionAsync(sessionId,
                "() => { document.body.insertAdjacentHTML('afterbegin', '<button>Third</button>'); }");
            var second = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));

            var firstRef = RefOf(first, "First");
            var secondRef = RefOf(first, "Second");
            RefOf(second.Snapshot!, "First").ShouldBe(firstRef);
            RefOf(second.Snapshot!, "Second").ShouldBe(secondRef);
            // A number, once issued, is never issued to another element in the session.
            int.Parse(RefOf(second.Snapshot!, "Third")[2..]).ShouldBeGreaterThan(RefNumbers(first).Max());
            second.RefCount.ShouldBe(3);
        });
    }

    // The attribute is a page's to write as well, for a use of its own or to pass for a number nobody drew: a control
    // that came with one was listed under it, and could not be acted on.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AControlThePageBroughtWithARefOfItsOwn_IsNumberedLikeAnyOther()
    {
        await HermeticPage.WithMarkupAsync(fixture, "<button>First</button>", async (sessionId, first) =>
        {
            await fixture.Browser.EvaluateOnSessionAsync(sessionId,
                """
                () => { document.body.insertAdjacentHTML('beforeend',
                    `<button data-ref="menu" onclick="this.textContent = 'Opened'">Menu</button><button data-ref="e-99999999999">Later</button><button data-ref="e-01">Other</button>`); }
                """);
            // Read before anything is numbered: what an action tells its changes against.
            var pressed = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(first, "First")));
            pressed.Status.ShouldBe(WebActionStatus.Success, pressed.ErrorMessage);
            var second = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));

            var next = RefNumbers(first).Max() + 1;
            RefNumbers(second.Snapshot!).ShouldBe([.. RefNumbers(first), next, next + 1, next + 2]);
            second.RefCount.ShouldBe(4);
            var opened = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(second.Snapshot!, "Menu")));
            opened.Status.ShouldBe(WebActionStatus.Success, opened.ErrorMessage);
        });
    }

    // A scoped look once wiped every ref on the page and numbered only its own region, so a ref
    // outside the scope died for a snapshot that never listed it.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AScopedSnapshot_LeavesTheRefsOutsideItsScopeActing()
    {
        await HermeticPage.WithMarkupAsync(fixture,
                """
                <button id="outside" onclick="this.textContent='Pressed'">Outside</button>
                <form id="region"><button type="button">Inside</button></form>
                """,
            async (sessionId, whole) =>
        {
            var scoped = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId, "#region"));

            RefOf(scoped.Snapshot!, "Inside").ShouldBe(RefOf(whole, "Inside"));
            var acted = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, RefOf(whole, "Outside")));
            acted.Status.ShouldBe(WebActionStatus.Success, acted.ErrorMessage);
        });
    }

    // A page that copies a stamped node copies its stamp with it (a carousel's clones, a row made
    // from the row above), and a ref naming two elements can act on neither.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ACopyOfAStampedElement_DrawsARefOfItsOwn()
    {
        await HermeticPage.WithMarkupAsync(fixture, """<button id="one">Row</button>""", async (sessionId, first) =>
        {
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
            refs.Min().ShouldBe(RefNumbers(first).Single());
            var acted = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, $"e-{refs.Max()}"));
            acted.Status.ShouldBe(WebActionStatus.Success, acted.ErrorMessage);
            acted.Snapshot.ShouldNotBeNull().ShouldContain("Copy pressed");
        });
    }

    // "The first in the document keeps the number" gave a row copied above its original the original's
    // ref: the one somebody was holding then pressed the copy.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ACopyPutBeforeItsOriginal_LeavesTheOriginalItsRef()
    {
        await HermeticPage.WithMarkupAsync(fixture, """<button id="one" onclick="this.textContent='Original pressed'">Row</button>""", async (sessionId, first) =>
        {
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
            var held = RefNumbers(first).Single();
            var acted = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, $"e-{held}"));
            acted.Status.ShouldBe(WebActionStatus.Success, acted.ErrorMessage);
            acted.Snapshot.ShouldNotBeNull().ShouldContain("Original pressed");
        });
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ASecondImageStamping_NumbersItsRefsAboveTheFirst()
    {
        // The picture must actually load. An address that 404s renders at its declared size
        // only until the request fails; once it does, Firefox stops honouring the CSS box and
        // the element collapses to its alt text — under a hundred pixels, so the second pass
        // filters it out as furniture and erases the ref the first pass stamped. That made
        // this test fail on whether the 404 had come back yet. A data URI decodes instantly
        // and cannot fail.
        await HermeticPage.WithMarkupAsync(
            fixture,
            $"""<img id="pic" src="{OnePixelPngDataUri}" style="width:300px;height:300px" alt="A chart">""",
            async (sessionId, _) =>
        {
            await WaitForImageToLoadAsync(sessionId, "pic");

            var first = await StampAsync(sessionId);
            var second = await StampAsync(sessionId);

            // A second pass over the same one-picture page must number above the first, never reissue it: the
            // first number answers the superseded wall (renumbered, not reused) and the second the picture.
            second.ShouldBeGreaterThan(first);
            var fetched = await fixture.Browser.FetchImagesAsync(
                new ImageFetchRequest(sessionId, [$"i-{first}", $"i-{second}"]));

            fetched.Images.Count.ShouldBe(2);
            fetched.Images[0].Status.ShouldBe(ImageFetchStatus.RefSuperseded);
            fetched.Images[1].Status.ShouldBe(ImageFetchStatus.Success);
            fetched.Images[1].Label.ShouldBe("A chart");
        });
    }

    private async Task<int> StampAsync(string sessionId)
    {
        await fixture.Browser.AnnotateImagesOnSessionAsync(sessionId);
        var stamped = await fixture.Browser.EvaluateOnSessionAsync<string>(
            sessionId, "() => document.getElementById('pic').getAttribute('data-img-ref') ?? ''");
        stamped.ShouldStartWith("i-");
        return int.Parse(stamped[2..]);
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

    private static IReadOnlyList<int> RefNumbers(string snapshot) =>
        RefTagRegex().Matches(snapshot)
            .Select(m => int.Parse(m.Groups[1].Value))
            .ToList();

    [GeneratedRegex(@"\[ref=e-(\d+)\]")]
    private static partial Regex RefTagRegex();
}