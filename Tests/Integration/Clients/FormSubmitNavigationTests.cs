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
        ASubmitTheServerIsSlowToAnswer_IsAnsweredFromThePageItLeadsTo,
        AClickWhoseRequestSendsThePageOn_AtOnce_IsAnsweredFromWhereItArrived,
        AClickWhoseRequestSendsThePageOn_AMomentLater_IsAnsweredFromWhereItArrived,
        AClickWhoseRequestIsLate_AndSendsThePageOn_IsAnsweredFromWhereItArrived,
        ASubmitAnsweredAtTheSameAddress_IsANewPage_WithRefsOfItsOwn,
        AMoveWithinThePage_KeepsItsRefs,
        AClickOnAPageStillWaitingOnARequestOfItsOwn_DoesNotWaitForIt);

    private const string Site = "https://slow-confirmation.test";

    private static readonly TimeSpan _pictureDelay = TimeSpan.FromSeconds(20);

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
                        Body = "<!doctype html><html><body><h1>Recibido tarde</h1></body></html>"
                    });
                    break;
                case "/asks-then-goes":
                    await route.FulfillAsync(new RouteFulfillOptions
                    {
                        ContentType = "text/html",
                        Body = """
                            <!doctype html><html><body>
                            <button onclick="fetch('/api').then(() => location.assign('/done'))">Pagar</button>
                            <button onclick="fetch('/api').then(() => setTimeout(() => location.assign('/slow-done'), 150))">Reservar</button>
                            <button onclick="setTimeout(() => fetch('/api').then(() => location.assign('/done')), 800)">Comprar</button>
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
                    await route.FulfillAsync(new RouteFulfillOptions
                    {
                        ContentType = "text/html",
                        Body = """
                            <!doctype html><html><body>
                            <a href="#abajo">Bajar</a>
                            <button onclick="history.pushState({}, '', '/within/otra'); this.textContent='Movido'">Mover</button>
                            <button id="abajo" onclick="this.textContent='Pulsado'">Pulsar</button>
                            </body></html>
                            """
                    });
                    break;
                case "/waiting":
                    // A page with a request of its own that is never answered: nothing the click asked for.
                    await route.FulfillAsync(new RouteFulfillOptions
                    {
                        ContentType = "text/html",
                        Body = """
                            <!doctype html><html><body>
                            <script>fetch('/slow.png');</script>
                            <button onclick="this.textContent='Hecho'">Marcar</button>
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
                    // The picture that holds the load event back long after the document is there.
                    await Task.Delay(_pictureDelay);
                    await route.FulfillAsync(new RouteFulfillOptions { Status = 404 });
                    break;
            }
        }
        catch (PlaywrightException)
        {
            // The session closed before the picture was answered.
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
            watch.Elapsed.ShouldBeLessThan(_pictureDelay / 2);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    private async Task ASubmitTheServerIsSlowToAnswer_IsAnsweredFromThePageItLeadsTo()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync("/slow-form", async (sessionId, snapshot) =>
        {
            var result = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Enviar")));

            result.Status.ShouldBe(WebActionStatus.Success, result.ErrorMessage);
            result.NavigationOccurred.ShouldBeTrue();
            result.Url.ShouldBe($"{Site}/slow-done");
            result.Snapshot.ShouldNotBeNull().ShouldContain("Recibido tarde");
        });
    }

    // The page goes on as its answer comes, or a moment after, as one does that shows its thanks first, or
    // whose script a loaded machine runs late: asked at once whether it was leaving that one said no, and the
    // answer was the page it left. Nor is the request always seen at once: the browser told of a site's first
    // over a second after the click on a loaded machine, and the click was answered as one that did nothing.
    private Task AClickWhoseRequestSendsThePageOn_AtOnce_IsAnsweredFromWhereItArrived() =>
        AClickWhoseRequestSendsThePageOn_IsAnsweredFromWhereItArrived("Pagar", "/done", "Recibido");

    private Task AClickWhoseRequestSendsThePageOn_AMomentLater_IsAnsweredFromWhereItArrived() =>
        AClickWhoseRequestSendsThePageOn_IsAnsweredFromWhereItArrived("Reservar", "/slow-done", "Recibido tarde");

    private Task AClickWhoseRequestIsLate_AndSendsThePageOn_IsAnsweredFromWhereItArrived() =>
        AClickWhoseRequestSendsThePageOn_IsAnsweredFromWhereItArrived("Comprar", "/done", "Recibido");

    private async Task AClickWhoseRequestSendsThePageOn_IsAnsweredFromWhereItArrived(string button, string arrives, string says)
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync("/asks-then-goes", async (sessionId, snapshot) =>
        {
            var result = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, button)));

            result.Status.ShouldBe(WebActionStatus.Success, result.ErrorMessage);
            result.NavigationOccurred.ShouldBeTrue();
            result.Url.ShouldBe($"{Site}{arrives}");
            result.Snapshot.ShouldNotBeNull().ShouldContain(says);
        });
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
    private async Task AMoveWithinThePage_KeepsItsRefs()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync("/within", async (sessionId, snapshot) =>
        {
            var press = RefOf(snapshot, "Pulsar");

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

    private async Task AClickOnAPageStillWaitingOnARequestOfItsOwn_DoesNotWaitForIt()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync("/waiting", async (sessionId, snapshot) =>
        {
            var watch = Stopwatch.StartNew();
            var result = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Marcar")));
            watch.Stop();

            result.Status.ShouldBe(WebActionStatus.Success, result.ErrorMessage);
            result.NavigationOccurred.ShouldBeFalse();
            result.Snapshot.ShouldNotBeNull().ShouldContain("Hecho");
            watch.Elapsed.ShouldBeLessThan(_pictureDelay / 2);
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