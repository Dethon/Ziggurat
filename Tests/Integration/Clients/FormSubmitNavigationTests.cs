using System.Diagnostics;
using System.Text.RegularExpressions;
using Domain.Contracts;
using Domain.Judgments;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// A gesture that sends the page somewhere is answered from where it arrived, and nobody has to say
// beforehand that it will: an action waits out the navigation it started, the request whose answer
// starts one, and the document that replaces this one at the same address. It waits for the page
// to change, not for its last picture: waiting for the load event made a submit cost thirty
// seconds whenever the event came late or was missed. The flag that asked for the wait
// (waitForNavigation) was a guess the model made before the click; left unset, a post the server
// took three seconds over answered "no visible changes".
[Collection(PlaywrightCollections.IsolatedSessionsG)]
public class FormSubmitNavigationTests(IsolatedSessionBrowserFixture fixture)
{
    [Trait("Category", "External")]
    [SkippableFact]
    public Task AnAction_IsAnsweredFromThePageItLeadsTo() => SideBySide.RunAsync(
        ASubmit_IsAnsweredOnceTheConfirmationIsThere_NotWhenItsPicturesLoad,
        ASubmitTheServerIsSlowToAnswer_ThenAClickWhoseRequestSendsThePageOnAtOnce_AreAnsweredFromWhereEachArrived,
        AClickWhoseRequestSendsThePageOnAMomentLater_ThenOneWhoseRequestIsLate_AreAnsweredFromWhereEachArrived,
        ASubmitAnsweredAtTheSameAddress_IsANewPage_WithRefsOfItsOwn,
        AMoveWithinThePage_KeepsItsRefs_AndWaitsForNoRequestOfThePagesOwn);

    private const string Site = "https://slow-confirmation.test";

    // Short of the thirty seconds that waiting for a load event which does not come was, and no closer to what an
    // answer takes: over twelve, with two suites at once.
    private static readonly TimeSpan _wellBeforeGivingUp = TimeSpan.FromSeconds(25);

    // Past the two seconds an action watches the page around its element for.
    private static readonly TimeSpan _slowAnswer = TimeSpan.FromSeconds(3);

    private static async Task ServeAsync(IRoute route)
    {
        var path = new Uri(route.Request.Url).AbsolutePath;
        try
        {
            switch (path)
            {
                case "/form":
                    await route.FulfillAsync(new RouteFulfillOptions
                    {
                        ContentType = "text/html",
                        Body = """
                            <!doctype html><html><body>
                            <form method="post" action="/done">
                              <label>Nombre <input name="nombre"></label>
                              <button type="submit">Enviar</button>
                            </form>
                            </body></html>
                            """
                    });
                    break;
                case "/slow-form":
                    await route.FulfillAsync(new RouteFulfillOptions
                    {
                        ContentType = "text/html",
                        Body = """
                            <!doctype html><html><body>
                            <form method="post" action="/slow-done"><button type="submit">Enviar</button></form>
                            </body></html>
                            """
                    });
                    break;
                case "/slow-done":
                    await Task.Delay(_slowAnswer);
                    await route.FulfillAsync(new RouteFulfillOptions
                    {
                        ContentType = "text/html",
                        Body = """
                            <!doctype html><html><body><h1>Recibido tarde</h1>
                            <button onclick="fetch('/api').then(() => location.assign('/done'))">Pagar</button>
                            <button onclick="setTimeout(() => fetch('/api').then(() => location.assign('/done')), 800)">Comprar</button>
                            </body></html>
                            """
                    });
                    break;
                case "/asks-then-goes":
                    await route.FulfillAsync(new RouteFulfillOptions
                    {
                        ContentType = "text/html",
                        Body = """
                            <!doctype html><html><body>
                            <button onclick="fetch('/api').then(() => setTimeout(() => location.assign('/slow-done'), 150))">Reservar</button>
                            </body></html>
                            """
                    });
                    break;
                case "/api":
                    await Task.Delay(_slowAnswer);
                    await route.FulfillAsync(new RouteFulfillOptions { ContentType = "application/json", Body = "{}" });
                    break;
                case "/same-address" when route.Request.Method == "POST":
                    await route.FulfillAsync(new RouteFulfillOptions
                    {
                        ContentType = "text/html",
                        Body = """
                            <!doctype html><html><body>
                            <h1>Guardado</h1><button onclick="this.textContent='Otra vez'">Otra</button>
                            </body></html>
                            """
                    });
                    break;
                case "/same-address":
                    await route.FulfillAsync(new RouteFulfillOptions
                    {
                        ContentType = "text/html",
                        Body = """
                            <!doctype html><html><body>
                            <form method="post"><button type="submit">Guardar</button></form>
                            </body></html>
                            """
                    });
                    break;
                case "/within":
                    // With a request of its own that is never answered: nothing a click asked for.
                    await route.FulfillAsync(new RouteFulfillOptions
                    {
                        ContentType = "text/html",
                        Body = """
                            <!doctype html><html><body>
                            <a href="#abajo">Bajar</a>
                            <button onclick="history.pushState({}, '', '/within/otra'); this.textContent='Movido'">Mover</button>
                            <button id="abajo" onclick="this.textContent='Pulsado'">Pulsar</button>
                            <button onclick="this.textContent='Hecho'">Marcar</button>
                            <script>fetch('/slow.png');</script>
                            </body></html>
                            """
                    });
                    break;
                case "/done":
                    await route.FulfillAsync(new RouteFulfillOptions
                    {
                        ContentType = "text/html",
                        Body = """
                            <!doctype html><html><body>
                            <h1>Recibido</h1><img src="/slow.png" width="200" height="200">
                            </body></html>
                            """
                    });
                    break;
                default:
                    // The picture, never answered: it holds the load event back for good.
                    break;
            }
        }
        catch (PlaywrightException)
        {
            // The session closed before a late answer was given.
        }
    }

    private async Task ASubmit_IsAnsweredOnceTheConfirmationIsThere_NotWhenItsPicturesLoad()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await fixture.Browser.RouteOnContextAsync($"{Site}/**", ServeAsync);
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var nav = await fixture.Browser.NavigateAsync(
                new BrowseRequest(sessionId, $"{Site}/form") { Caller = JudgmentCaller.None });
            nav.Status.ShouldBe(BrowseStatus.Success);
            var snapshot = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));
            var submit = Regex.Match(snapshot.Snapshot!, @"button ""Enviar"" \[ref=(e-\d+)\]").Groups[1].Value;
            submit.ShouldNotBeNullOrEmpty();

            var watch = Stopwatch.StartNew();
            var result = await fixture.Browser.ActionAsync(new WebActionRequest(
                sessionId, submit, WebActionType.Click));
            watch.Stop();

            result.Status.ShouldBe(WebActionStatus.Success, result.ErrorMessage);
            result.NavigationOccurred.ShouldBeTrue();
            result.Url.ShouldBe($"{Site}/done");
            result.Snapshot.ShouldNotBeNull().ShouldContain("Recibido");
            watch.Elapsed.ShouldBeLessThan(_wellBeforeGivingUp);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // The page goes on as its answer comes, or a moment after, as one does that shows its thanks first, or
    // whose script a loaded machine runs late: asked at once whether it was leaving that one said no, and the
    // answer was the page it left. Nor is the request always seen at once: the browser told of a site's first
    // over a second after the click on a loaded machine, and the click was answered as one that did nothing.
    private Task ASubmitTheServerIsSlowToAnswer_ThenAClickWhoseRequestSendsThePageOnAtOnce_AreAnsweredFromWhereEachArrived() =>
        EachIsAnsweredFromWhereItArrived("/slow-form", ("Enviar", "/slow-done", "Recibido tarde"), ("Pagar", "/done", "Recibido"));

    private Task AClickWhoseRequestSendsThePageOnAMomentLater_ThenOneWhoseRequestIsLate_AreAnsweredFromWhereEachArrived() =>
        EachIsAnsweredFromWhereItArrived("/asks-then-goes", ("Reservar", "/slow-done", "Recibido tarde"), ("Comprar", "/done", "Recibido"));

    // A click is given a second and a half to show that it asked for anything, and two suites at once have outlasted
    // it: the claim is read off one where the page was seen to leave.
    private async Task EachIsAnsweredFromWhereItArrived(string opens, params (string Button, string Arrives, string Says)[] clicks) =>
        (await LatencyBudget.HoldsOnceAsync(() => EachWasSeenToLeaveAsync(opens, clicks))).ShouldBeTrue(opens);

    private async Task<bool> EachWasSeenToLeaveAsync(string opens, (string Button, string Arrives, string Says)[] clicks)
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var left = 0;
        await WithPageAsync(opens, async (sessionId, snapshot) =>
        {
            foreach (var (button, arrives, says) in clicks)
            {
                var result = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, button)));

                result.Status.ShouldBe(WebActionStatus.Success, $"{button}: {result.ErrorMessage}");
                if (!result.NavigationOccurred)
                {
                    return;
                }

                left++;
                result.Url.ShouldBe($"{Site}{arrives}", button);
                snapshot = result.Snapshot.ShouldNotBeNull(button);
                snapshot.ShouldContain(says, customMessage: button);
            }
        });
        return left == clicks.Length;
    }

    // A form that posts to its own address is answered by a new document under the old url. Read as
    // "nothing navigated", the answer was a diff whose unchanged lines kept refs the new page never
    // stamped.
    private async Task ASubmitAnsweredAtTheSameAddress_IsANewPage_WithRefsOfItsOwn()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync("/same-address", async (sessionId, snapshot) =>
        {
            var save = RefOf(snapshot, "Guardar");
            var result = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, save));

            result.Status.ShouldBe(WebActionStatus.Success, result.ErrorMessage);
            result.NavigationOccurred.ShouldBeTrue();
            result.Snapshot.ShouldNotBeNull().ShouldContain("Guardado");

            var again = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, RefOf(result.Snapshot!, "Otra")));
            again.Status.ShouldBe(WebActionStatus.Success, again.ErrorMessage);
            again.Snapshot.ShouldNotBeNull().ShouldContain("Otra vez");

            var stale = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, save));
            stale.Status.ShouldBe(WebActionStatus.RefSuperseded);
        });
    }

    // The address moved and the document did not: every element is where it was, so its ref is too.
    // A link to a part of the page once cost every ref on it.
    private async Task AMoveWithinThePage_KeepsItsRefs_AndWaitsForNoRequestOfThePagesOwn()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync("/within", async (sessionId, snapshot) =>
        {
            var press = RefOf(snapshot, "Pulsar");

            var watch = Stopwatch.StartNew();
            var marked = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Marcar")));
            watch.Stop();
            marked.Status.ShouldBe(WebActionStatus.Success, marked.ErrorMessage);
            marked.NavigationOccurred.ShouldBeFalse();
            marked.Snapshot.ShouldNotBeNull().ShouldContain("Hecho");
            watch.Elapsed.ShouldBeLessThan(_wellBeforeGivingUp);

            var jumped = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Bajar")));
            jumped.Status.ShouldBe(WebActionStatus.Success, jumped.ErrorMessage);
            jumped.Url.ShouldBe($"{Site}/within#abajo");
            jumped.NavigationOccurred.ShouldBeFalse();

            var moved = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Mover")));
            moved.Status.ShouldBe(WebActionStatus.Success, moved.ErrorMessage);
            moved.Url.ShouldBe($"{Site}/within/otra");
            moved.NavigationOccurred.ShouldBeTrue();
            RefOf(moved.Snapshot.ShouldNotBeNull(), "Pulsar").ShouldBe(press);

            var pressed = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, press));
            pressed.Status.ShouldBe(WebActionStatus.Success, pressed.ErrorMessage);
            pressed.Snapshot.ShouldNotBeNull().ShouldContain("Pulsado");
        });
    }

    private async Task WithPageAsync(string path, Func<string, string, Task> test)
    {
        await fixture.Browser.RouteOnContextAsync($"{Site}/**", ServeAsync);
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var nav = await fixture.Browser.NavigateAsync(
                new BrowseRequest(sessionId, $"{Site}{path}") { Caller = JudgmentCaller.None });
            nav.Status.ShouldBe(BrowseStatus.Success, nav.ErrorMessage);
            var snapshot = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));
            await test(sessionId, snapshot.Snapshot.ShouldNotBeNull());
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }
}