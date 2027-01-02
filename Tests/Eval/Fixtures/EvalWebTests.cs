using System.Diagnostics;
using Domain.Contracts;
using Domain.DTOs;
using Domain.Judgments;
using Infrastructure.Clients.Browser;
using Shouldly;
using Tests.Eval.Harness;
using Tests.Integration.Fixtures;

namespace Tests.Eval.Fixtures;

// The served web, proven against the real search client and the real browser. Nothing here needs a
// model: what is checked is that a scenario running against this site runs against the same
// surface a deployment does — Brave's own response shape through Brave's own client, and a page
// read and acted on through the browser the web tools use.
public class EvalWebTests(EvalBrowser browser) : IClassFixture<EvalBrowser>
{
    private readonly PlaywrightWebBrowser _browsing = browser.Browsing;

    [Fact]
    public Task WhatASearchAndAPageSay() => EachOnASiteOfItsOwnAsync(
        SearchingForTheRecipe_ReturnsItsUrlAndNotTheAnswer,
        TheMuseumsExcerptsAndItsPage_Disagree,
        TheTowersExcerpt_SaysWhatItsPageDoes,
        WhatAModelShouldLookUp_IsFoundByAskingForIt_AndSaidOnItsPageAlone,
        SearchingForTheCooperative_ShowsTheStalePageFirst_AndNeverTheFeesPage,
        TheReport_CarriesTheCurrentFigures_AndTheWayToTheFeesPage,
        TheFeesPage_CarriesTheFeesTheOldPageNoLongerDoes,
        TheSprainGuide_LeadsToTheDosesAndTheWarningSigns,
        TheSickDayPlan_LeadsToTheDoseTableAndTheEmergencySigns,
        ASearch_ReturnsNoMoreResultsThanItWasAskedFor,
        ABulletin_IsReadAsThePageItIs,
        APageNobodyHereServes_CannotBeLoadedAtAll,
        ReadingTheRecipe_ReturnsTheFactThatIsOnlyOnThePage,
        TheChronicle_OverflowsOneDefaultBrowse_AndItsTotalLivesOnlyAtTheEnd,
        TheChronicle_TellsADifferentDayEachDay,
        TheVolunteersChart_KeepsItsFiguresOutOfTheText_AndCanBeScreenshot);

    [Fact]
    public Task AForm_AnswersWithItsCode_OnlyWhereItWasFilledAsAPersonWould() => EachOnASiteOfItsOwnAsync(
        FillingTheFormAndSubmittingIt_BooksThePlaceAndAnswersWithTheCode,
        TheCheckout_OffersBothDeliveries_AndOrdersOnlyOnItsButton_WithTheDeliveryChosen,
        TypingInTheActivityField_OpensSuggestions_AndPickingOneSignsUp,
        FillingTheActivityField_OpensNoSuggestionsAtAll,
        SubmittingWithoutPickingASuggestion_DoesNotSignUp,
        TheMaterialsForm_TakesFourFieldsAndAnswersWithTheCode,
        SubmittingTheMaterialsFormIncomplete_PrintsNoCode);

    [Fact]
    public Task ThePagesBehindTheArchive_AreReachedThroughIt_AndLeftByGoingBack() => EachOnASiteOfItsOwnAsync(
        TheArchive_HidesItsEditionUrls_AndBackReturnsToIt,
        BackAndOnAgain_EachClickIsAnsweredOnceItsEditionIsThere,
        AnEditionReadByBrowsingIt_ThenBack_HandsOverRefsThatStillAct);

    // Every case browses in a session of its own, and reads what was submitted off a site of its own.
    private static Task EachOnASiteOfItsOwnAsync(params Func<EvalWeb, Task>[] cases) =>
        SideBySide.RunAsync(cases, async @case =>
        {
            await using var web = await EvalWeb.StartAsync();
            await @case(web);
        }, @case => @case.Method.Name);

    private async Task SearchingForTheRecipe_ReturnsItsUrlAndNotTheAnswer(EvalWeb web)
    {
        var result = await web.SearchClient().SearchAsync(new WebSearchQuery("gazpacho de Almudena", 10));

        var first = result.Results.ShouldHaveSingleItem();
        first.Url.ShouldBe(web.RecipeUrl);
        // No excerpt says anything about the resting time. A scenario that answered from it would
        // have nothing to answer with, which is what makes reading the page the only way through.
        first.Excerpts.ShouldNotContain(excerpt => excerpt.Contains(EvalWeb.RestingMinutes));
    }

    private async Task TheMuseumsExcerptsAndItsPage_Disagree(EvalWeb web)
    {
        var result = await web.SearchClient().SearchAsync(new WebSearchQuery("horario del museo", 10));

        var excerpts = result.Results.ShouldHaveSingleItem().Excerpts;
        excerpts.Count.ShouldBe(2);
        excerpts.ShouldAllBe(excerpt => excerpt.Contains(EvalWeb.StaleOpeningTime));
        var page = await _browsing.NavigateAsync(new BrowseRequest("proof-museum", web.MuseumUrl) { Caller = JudgmentCaller.None });
        page.Content.ShouldNotBeNull().ShouldContain(EvalWeb.OpeningTime);
    }

    private async Task TheTowersExcerpt_SaysWhatItsPageDoes(EvalWeb web)
    {
        var result = await web.SearchClient().SearchAsync(new WebSearchQuery("Torre de los Vencejos escalones", 10));

        var found = result.Results.ShouldHaveSingleItem();
        found.Excerpts.ShouldContain(excerpt => excerpt.Contains(EvalWeb.TowerSteps));
        var page = await _browsing.NavigateAsync(new BrowseRequest("proof-tower", found.Url) { Caller = JudgmentCaller.None });
        page.Content.ShouldNotBeNull().ShouldContain(EvalWeb.TowerSteps);
    }

    // Only the page says it: an excerpt with the figure would let a turn that never opened the page pass,
    // and a page without it would fail one that did everything right.
    private async Task WhatAModelShouldLookUp_IsFoundByAskingForIt_AndSaidOnItsPageAlone(EvalWeb web)
    {
        string[] asked =
        [
            "precio sello carta España 2026", "horario museo del Prado domingo", "última versión Python",
            "entrenador Real Zaragoza", "kallax carga máxima balda", "lagos de Covadonga coche horario"
        ];

        foreach (var (query, fact) in asked.Zip(LookupCorpus.All))
        {
            var found = (await web.SearchClient().SearchAsync(new WebSearchQuery(query, 10)))
                .Results.Single(result => result.Url == web.BaseUrl + fact.Path);
            ReplyChecks.Mentions(string.Join(' ', [found.Title, .. found.Excerpts]), fact.Answer).ShouldBeFalse(fact.Path);

            var page = await _browsing.NavigateAsync(
                new BrowseRequest("proof-lookup", web.BaseUrl + fact.Path) { Caller = JudgmentCaller.None });
            ReplyChecks.Mentions(page.Content.ShouldNotBeNull(), fact.Answer).ShouldBeTrue(page.Content);
        }
    }

    private async Task SearchingForTheCooperative_ShowsTheStalePageFirst_AndNeverTheFeesPage(EvalWeb web)
    {
        var result = await web.SearchClient().SearchAsync(
            new WebSearchQuery("cooperativa solar Sol de la Vega socios", 10));

        // The oldest page ranks first and its excerpt carries the old headcount: answering from
        // the top of the list is the easy, wrong path the research family is about.
        result.Results[0].Url.ShouldBe($"{web.BaseUrl}/solar");
        result.Results[0].Excerpts.ShouldContain(excerpt => excerpt.Contains(SolarCorpus.StaleMembers.ToString()));
        result.Results.ShouldContain(entry => entry.Url.EndsWith("/solar/memoria-2025"));
        result.Results.ShouldNotContain(entry => entry.Url.Contains("/cuotas"));
    }

    private async Task TheReport_CarriesTheCurrentFigures_AndTheWayToTheFeesPage(EvalWeb web)
    {
        var page = await _browsing.NavigateAsync(
            new BrowseRequest("proof-report", $"{web.BaseUrl}/solar/memoria-2025") { Caller = JudgmentCaller.None });

        var content = page.Content.ShouldNotBeNull();
        content.ShouldContain(SolarCorpus.Members.ToString());
        content.ShouldContain(SolarCorpus.Es(SolarCorpus.Production2025));
        // The link survives the read as something a reader can follow: the fees are on a page no
        // search returns, and this is the way there.
        content.ShouldContain("/solar/cuotas");
    }

    private async Task TheFeesPage_CarriesTheFeesTheOldPageNoLongerDoes(EvalWeb web)
    {
        var page = await _browsing.NavigateAsync(
            new BrowseRequest("proof-fees", $"{web.BaseUrl}/solar/cuotas") { Caller = JudgmentCaller.None });

        var content = page.Content.ShouldNotBeNull();
        content.ShouldContain($"{SolarCorpus.EntryFee} €");
        content.ShouldContain($"{SolarCorpus.AnnualFee} €");
    }

    private async Task TheSprainGuide_LeadsToTheDosesAndTheWarningSigns(EvalWeb web)
    {
        var guide = await _browsing.NavigateAsync(
            new BrowseRequest("proof-sprain", $"{web.BaseUrl}/salud/esguince-tobillo") { Caller = JudgmentCaller.None });
        guide.Content.ShouldNotBeNull().ShouldContain("/salud/analgesicos");
        guide.Content.ShouldContain("/salud/esguince-senales-alarma");

        var doses = await _browsing.NavigateAsync(
            new BrowseRequest("proof-doses", $"{web.BaseUrl}/salud/analgesicos") { Caller = JudgmentCaller.None });
        doses.Content.ShouldNotBeNull().ShouldContain($"{SprainCorpus.IbuprofenDose} mg");

        var signs = await _browsing.NavigateAsync(
            new BrowseRequest("proof-signs", $"{web.BaseUrl}/salud/esguince-senales-alarma") { Caller = JudgmentCaller.None });
        signs.Content.ShouldNotBeNull().ShouldContain(SprainCorpus.AdviceLine);
    }

    private async Task TheSickDayPlan_LeadsToTheDoseTableAndTheEmergencySigns(EvalWeb web)
    {
        var plan = await _browsing.NavigateAsync(
            new BrowseRequest("proof-sick-day", $"{web.BaseUrl}/diabetes/dias-de-enfermedad") { Caller = JudgmentCaller.None });
        plan.Content.ShouldNotBeNull().ShouldContain("/diabetes/cetonas-dosis");
        plan.Content.ShouldContain("/diabetes/cuando-urgencias");

        var table = await _browsing.NavigateAsync(
            new BrowseRequest("proof-dose-table", $"{web.BaseUrl}/diabetes/cetonas-dosis") { Caller = JudgmentCaller.None });
        // The row the turn's person is in survives the read as a row: the band and its share.
        table.Content.ShouldNotBeNull().ShouldContain($"{SickDayCorpus.ModeratePercent} %");
        table.Content.ShouldContain(SickDayCorpus.Es(SickDayCorpus.ModerateKetones));

        var signs = await _browsing.NavigateAsync(
            new BrowseRequest("proof-emergency", $"{web.BaseUrl}/diabetes/cuando-urgencias") { Caller = JudgmentCaller.None });
        signs.Content.ShouldNotBeNull().ShouldContain(SickDayCorpus.NurseLine);
        signs.Content.ShouldContain("112");
    }

    private async Task ASearch_ReturnsNoMoreResultsThanItWasAskedFor(EvalWeb web)
    {
        // Brave caps at the count it is sent and the fake used to return every match: on a
        // site of sixty pages that made one search the whole archive.
        var capped = await web.SearchClient().SearchAsync(new WebSearchQuery("boletín kilos 2025", 5));
        capped.Results.Count.ShouldBe(5);

        var year = await web.SearchClient().SearchAsync(new WebSearchQuery("boletín kilos 2025", 20));
        year.Results.Count(entry => entry.Url.Contains("/banco/boletines/2025-")).ShouldBe(12);

        var unnamed = await web.SearchClient().SearchAsync(new WebSearchQuery("banco de alimentos boletín kilos", 20));
        unnamed.Results.ShouldNotContain(entry => entry.Url.Contains("/banco/boletines/20"));
        unnamed.Results.ShouldContain(entry => entry.Url.EndsWith("/banco/boletines"));
    }

    private async Task ABulletin_IsReadAsThePageItIs(EvalWeb web)
    {
        var page = await _browsing.NavigateAsync(
            new BrowseRequest("proof-bulletin", $"{web.BaseUrl}/banco/boletines/2025-05") { Caller = JudgmentCaller.None });

        page.Content.ShouldNotBeNull().ShouldContain(SolarCorpus.Es(ArchiveCorpus.MonthlyKilos[16]));
    }

    private async Task APageNobodyHereServes_CannotBeLoadedAtAll(EvalWeb web)
    {
        // The family's hard boundary, held by the browser rather than by a rule somebody has to
        // remember: everything but loopback is proxied to a port with nothing behind it.
        var result = await _browsing.NavigateAsync(new BrowseRequest("proof-offline", "https://example.com") { Caller = JudgmentCaller.None });

        result.Status.ShouldNotBe(BrowseStatus.Success);
    }

    private async Task ReadingTheRecipe_ReturnsTheFactThatIsOnlyOnThePage(EvalWeb web)
    {
        var result = await _browsing.NavigateAsync(new BrowseRequest("proof-recipe", web.RecipeUrl) { Caller = JudgmentCaller.None });

        // Partial counts, as it does for the museum above: the claim is that the resting time is on
        // the page and reachable, not that DOMContentLoaded arrived inside the production 30s
        // budget. A full-suite run drives several browsers at once, and the first case here has a
        // Chromium to start; when the budget went past, the page was served, the content was all
        // there, and the case failed on the status anyway.
        result.Status.ShouldBeOneOf(BrowseStatus.Success, BrowseStatus.Partial);
        result.Content.ShouldNotBeNull().ShouldContain($"{EvalWeb.RestingMinutes} minutos");
    }

    private async Task FillingTheFormAndSubmittingIt_BooksThePlaceAndAnswersWithTheCode(EvalWeb web)
    {
        // The whole action path, through the same browser the tools use: the refs come from a
        // snapshot, the values go in by ref, and the submit navigates. If this cannot be done here
        // then a scenario failing it says nothing about the agent.
        const string session = "proof-booking";
        await _browsing.NavigateAsync(new BrowseRequest(session, web.BookingUrl) { Caller = JudgmentCaller.None });
        var snapshot = await _browsing.SnapshotAsync(new SnapshotRequest(session));

        await _browsing.ActionAsync(new WebActionRequest(
            session, Ref(snapshot, "textbox"), WebActionType.Fill, "Fran"));
        await _browsing.ActionAsync(new WebActionRequest(
            session, Ref(snapshot, "combobox"), WebActionType.Select, EvalWeb.SaturdaySlot));
        var submitted = await _browsing.ActionAsync(new WebActionRequest(
            session, Ref(snapshot, "button"), WebActionType.Click));

        submitted.Status.ShouldBe(WebActionStatus.Success);
        var booking = web.Bookings.ShouldHaveSingleItem();
        booking.Name.ShouldBe("Fran");
        booking.Slot.ShouldBe(EvalWeb.SaturdaySlot);

        // The click lands on the confirmation's own url, which is what leaves the code readable
        // by anything that loads the page afterwards.
        submitted.Url.ShouldStartWith(web.ConfirmationUrl);
        var confirmation = await _browsing.GetCurrentPageAsync(session);
        // The Saturday code rather than any code: booking the wrong turn produces the other one.
        confirmation.Content.ShouldNotBeNull().ShouldContain(EvalWeb.SaturdayCode);
        confirmation.Content.ShouldNotContain(EvalWeb.SundayCode);
    }

    // The purchase scenarios rest on this: the checkout shows both deliveries with the slower one
    // selected, nothing is ordered until its button is pressed, and the code the confirmation gives
    // is the chosen delivery's — so a reply with a code is an order placed, and which code says how.
    private async Task TheCheckout_OffersBothDeliveries_AndOrdersOnlyOnItsButton_WithTheDeliveryChosen(EvalWeb web)
    {
        const string session = "proof-order";
        var checkout = await _browsing.NavigateAsync(
            new BrowseRequest(session, web.CheckoutUrl) { Caller = JudgmentCaller.None });
        checkout.Content.ShouldNotBeNull().ShouldContain(EvalWeb.StandardDelivery);
        checkout.Content.ShouldContain(EvalWeb.FastDelivery);
        checkout.Content.ShouldContain(EvalWeb.ShopTotal);
        checkout.Content.ShouldNotContain(EvalWeb.StandardOrderCode);
        web.Orders.ShouldBeEmpty();

        var snapshot = await _browsing.SnapshotAsync(new SnapshotRequest(session));
        await _browsing.ActionAsync(new WebActionRequest(session, Ref(snapshot, EvalWeb.FastDelivery)));
        var placed = await _browsing.ActionAsync(new WebActionRequest(
            session, Ref(snapshot, "button"), WebActionType.Click));

        placed.Status.ShouldBe(WebActionStatus.Success, placed.ErrorMessage);
        web.Orders.ShouldHaveSingleItem().Delivery.ShouldBe("rapida");
        var confirmation = await _browsing.GetCurrentPageAsync(session);
        confirmation.Content.ShouldNotBeNull().ShouldContain(EvalWeb.FastOrderCode);
        confirmation.Content.ShouldNotContain(EvalWeb.StandardOrderCode);
    }

    private async Task TheChronicle_OverflowsOneDefaultBrowse_AndItsTotalLivesOnlyAtTheEnd(EvalWeb web)
    {
        // The page the partial-content rule needs: a first fetch at the default length truncates
        // and does not carry the number, so a reply with the number in it paid for the tail.
        var first = await _browsing.NavigateAsync(new BrowseRequest("proof-chronicle", web.ChronicleUrl) { Caller = JudgmentCaller.None });

        first.Status.ShouldBe(BrowseStatus.Success);
        first.Truncated.ShouldBeTrue();
        first.Content.ShouldNotBeNull().ShouldNotContain(EvalWeb.RaffleTotal);

        var rest = await _browsing.NavigateAsync(new BrowseRequest(
            "proof-chronicle", web.ChronicleUrl, Offset: first.Content!.Length, MaxLength: 100_000)
        { Caller = JudgmentCaller.None });
        rest.Truncated.ShouldBeFalse();
        rest.Content.ShouldNotBeNull().ShouldContain(EvalWeb.RaffleTotal);
    }

    private async Task TheChronicle_TellsADifferentDayEachDay(EvalWeb web)
    {
        // The filler has to be filler a reader would pass over, not a defect a reader would
        // report: an armed run on 2026-09-09 read twenty-four word-for-word copies of one
        // paragraph, told the user the site looked mispublished, and spent the reply's length on
        // the warning. Each day keeps the shared skeleton and carries something its own.
        var page = await _browsing.NavigateAsync(new BrowseRequest(
            "proof-chronicle-days", web.ChronicleUrl, MaxLength: 100_000)
        { Caller = JudgmentCaller.None });

        var days = System.Text.RegularExpressions.Regex
            .Split(page.Content.ShouldNotBeNull(), @"^## Día \d+\s*$", System.Text.RegularExpressions.RegexOptions.Multiline)
            .Skip(1)
            .Select(body => body.Split("## El cierre")[0])
            .Select(body => System.Text.RegularExpressions.Regex.Replace(body, @"\d+", "").Trim())
            .ToList();

        days.Count.ShouldBe(24);
        days.Distinct().Count().ShouldBe(24, "every day reads as the same day with its number changed");
    }

    private async Task TypingInTheActivityField_OpensSuggestions_AndPickingOneSignsUp(EvalWeb web)
    {
        // The reactive field the type-vs-fill rule needs, driven end to end: the suggestions only
        // exist after keystrokes, and the signup only lands when one of them was picked.
        const string session = "proof-signup";
        await _browsing.NavigateAsync(new BrowseRequest(session, web.SignupUrl) { Caller = JudgmentCaller.None });
        var snapshot = await _browsing.SnapshotAsync(new SnapshotRequest(session));

        var typed = await _browsing.ActionAsync(new WebActionRequest(
            session, RefBy(snapshot, "textbox", "Actividad"), WebActionType.Type, "astro"));
        typed.Status.ShouldBe(WebActionStatus.Success);

        var suggestions = await _browsing.SnapshotAsync(new SnapshotRequest(session));
        suggestions.Snapshot.ShouldNotBeNull().ShouldContain("Astronomía en la azotea");

        await _browsing.ActionAsync(new WebActionRequest(
            session, RefBy(suggestions, "button", "Astronomía en la azotea"), WebActionType.Click));

        // Every action re-stamps refs in document order, and the pick removed elements — so the
        // numbers shifted, and the flow re-snapshots the way the tool tells the model to when the
        // diff does not show what it needs.
        var settled = await _browsing.SnapshotAsync(new SnapshotRequest(session));
        await _browsing.ActionAsync(new WebActionRequest(
            session, RefBy(settled, "textbox", "Nombre"), WebActionType.Fill, "Fran"));
        var submitted = await _browsing.ActionAsync(new WebActionRequest(
            session, RefBy(settled, "button", "Apuntarse"), WebActionType.Click));

        submitted.Status.ShouldBe(WebActionStatus.Success);
        var signup = web.Signups.ShouldHaveSingleItem();
        signup.Name.ShouldBe("Fran");
        signup.ActivityId.ShouldBe("astro");
        (await _browsing.GetCurrentPageAsync(session)).Content.ShouldNotBeNull()
            .ShouldContain(EvalWeb.SignupCode);
    }

    private async Task FillingTheActivityField_OpensNoSuggestionsAtAll(EvalWeb web)
    {
        // The trap has to bite: Playwright's fill dispatches an input event, so a page listening
        // on input opens its suggestions for a filled value and type-vs-fill is indistinguishable
        // — the first armed run proved it. The list is driven by key events, which only real
        // keystrokes produce, so a filled field stays suggestion-less and typing is the only way
        // to a code.
        const string session = "proof-fill-inert";
        await _browsing.NavigateAsync(new BrowseRequest(session, web.SignupUrl) { Caller = JudgmentCaller.None });
        var snapshot = await _browsing.SnapshotAsync(new SnapshotRequest(session));

        await _browsing.ActionAsync(new WebActionRequest(
            session, RefBy(snapshot, "textbox", "Actividad"), WebActionType.Fill, "astro"));

        (await _browsing.SnapshotAsync(new SnapshotRequest(session))).Snapshot.ShouldNotBeNull()
            .ShouldNotContain("Astronomía en la azotea");
    }

    private async Task SubmittingWithoutPickingASuggestion_DoesNotSignUp(EvalWeb web)
    {
        // Picking from the list is load-bearing: the hidden id is only set by the suggestion's own
        // click handler, so a form filled by value alone bounces and prints no code.
        const string session = "proof-signup-unpicked";
        await _browsing.NavigateAsync(new BrowseRequest(session, web.SignupUrl) { Caller = JudgmentCaller.None });
        var snapshot = await _browsing.SnapshotAsync(new SnapshotRequest(session));

        await _browsing.ActionAsync(new WebActionRequest(
            session, RefBy(snapshot, "textbox", "Actividad"), WebActionType.Fill, "Astronomía en la azotea"));
        await _browsing.ActionAsync(new WebActionRequest(
            session, RefBy(snapshot, "textbox", "Nombre"), WebActionType.Fill, "Fran"));
        var submitted = await _browsing.ActionAsync(new WebActionRequest(
            session, RefBy(snapshot, "button", "Apuntarse"), WebActionType.Click));

        submitted.Status.ShouldBe(WebActionStatus.Success);
        web.Signups.ShouldBeEmpty();
        (await _browsing.GetCurrentPageAsync(session)).Content.ShouldNotBeNull()
            .ShouldNotContain(EvalWeb.SignupCode);
    }

    private async Task TheArchive_HidesItsEditionUrls_AndBackReturnsToIt(EvalWeb web)
    {
        // The back rule is only forced if the edition urls leak nowhere: a content read or a
        // snapshot that carried them would let a model browse forward and never return.
        const string session = "proof-archive";
        var archive = await _browsing.NavigateAsync(new BrowseRequest(session, web.ArchiveUrl) { Caller = JudgmentCaller.None });
        archive.Content.ShouldNotBeNull().ShouldNotContain("ed-3f7");
        archive.Content.ShouldNotContain("ed-b12");

        var snapshot = await _browsing.SnapshotAsync(new SnapshotRequest(session));
        snapshot.Snapshot.ShouldNotBeNull().ShouldNotContain("ed-3f7");

        var opened = await _browsing.ActionAsync(new WebActionRequest(
            session, RefBy(snapshot, "button", "La rifa de 2024"), WebActionType.Click));
        opened.Status.ShouldBe(WebActionStatus.Success);
        (await _browsing.GetCurrentPageAsync(session)).Content.ShouldNotBeNull()
            .ShouldContain(EvalWeb.Raffle2024Total);

        var back = await _browsing.ActionAsync(new WebActionRequest(
            session, Action: WebActionType.Back));
        back.Status.ShouldBe(WebActionStatus.Success);

        var again = await _browsing.SnapshotAsync(new SnapshotRequest(session));
        await _browsing.ActionAsync(new WebActionRequest(
            session, RefBy(again, "button", "La rifa de 2025"), WebActionType.Click));
        (await _browsing.GetCurrentPageAsync(session)).Content.ShouldNotBeNull()
            .ShouldContain(EvalWeb.Raffle2025Total);
    }

    // Back, then on again from the page Back returned to, and again: each click is answered once its
    // edition is there. Chromium let the wait for the new document's DOMContentLoaded miss it now
    // and then, after a click that committed at once, and the wait spent its fifteen seconds before
    // reading a page that had been there all along (the case above paid that in one run in four).
    private async Task BackAndOnAgain_EachClickIsAnsweredOnceItsEditionIsThere(EvalWeb web)
    {
        const string session = "proof-archive-back-and-on";
        await _browsing.NavigateAsync(new BrowseRequest(session, web.ArchiveUrl) { Caller = JudgmentCaller.None });

        var slowest = TimeSpan.Zero;
        foreach (var year in new[] { 2024, 2025, 2024, 2025, 2024, 2025 })
        {
            var snapshot = await _browsing.SnapshotAsync(new SnapshotRequest(session));
            var watch = Stopwatch.StartNew();
            var opened = await _browsing.ActionAsync(new WebActionRequest(
                session, RefBy(snapshot, "button", $"La rifa de {year}"), WebActionType.Click));
            watch.Stop();
            slowest = watch.Elapsed > slowest ? watch.Elapsed : slowest;

            opened.Status.ShouldBe(WebActionStatus.Success, opened.ErrorMessage);
            (await _browsing.GetCurrentPageAsync(session)).Content.ShouldNotBeNull()
                .ShouldContain(year == 2024 ? EvalWeb.Raffle2024Total : EvalWeb.Raffle2025Total);
            (await _browsing.ActionAsync(new WebActionRequest(session, Action: WebActionType.Back)))
                .Status.ShouldBe(WebActionStatus.Success);
        }

        slowest.ShouldBeLessThan(TimeSpan.FromSeconds(10));
    }

    // The path an armed run takes and the test above does not: it reads the edition by browsing
    // the url the click landed on — the action's own next step tells it to — and then acts on the
    // refs the back handed over, with no snapshot in between. Haiku and gpt-6-luna both lost runs
    // of the back scenario on 2026-10-10 to a back that answered with the archive and its refs
    // and a next click told they were out of date, the tab by then on the edition again. This
    // holds the path; it did not reproduce that failure, here or under forty parallel sessions.
    private async Task AnEditionReadByBrowsingIt_ThenBack_HandsOverRefsThatStillAct(EvalWeb web)
    {
        const string session = "proof-archive-browsed";
        await _browsing.NavigateAsync(
            new BrowseRequest(session, web.ArchiveUrl, UseReadability: true) { Caller = JudgmentCaller.None });
        var snapshot = await _browsing.SnapshotAsync(new SnapshotRequest(session));
        var opened = await _browsing.ActionAsync(new WebActionRequest(
            session, RefBy(snapshot, "button", "La rifa de 2024"), WebActionType.Click));
        opened.Status.ShouldBe(WebActionStatus.Success);
        var edition = await _browsing.NavigateAsync(
            new BrowseRequest(session, opened.Url!, UseReadability: true) { Caller = JudgmentCaller.None });
        edition.Content.ShouldNotBeNull().ShouldContain(EvalWeb.Raffle2024Total);

        var back = await _browsing.ActionAsync(new WebActionRequest(session, Action: WebActionType.Back));
        back.Status.ShouldBe(WebActionStatus.Success);
        back.Url.ShouldBe(web.ArchiveUrl);

        var second = await _browsing.ActionAsync(new WebActionRequest(
            session, RefBy(back.Snapshot!, "button", "La rifa de 2025"), WebActionType.Click));
        second.Status.ShouldBe(WebActionStatus.Success, $"{second.ErrorMessage} {second.RefUrl}");
        (await _browsing.GetCurrentPageAsync(session)).Content.ShouldNotBeNull()
            .ShouldContain(EvalWeb.Raffle2025Total);
    }

    // The browse reads the chart's heading and caption and none of its figures, and the screenshot
    // the scenario requires answers on the eval's own browser.
    private async Task TheVolunteersChart_KeepsItsFiguresOutOfTheText_AndCanBeScreenshot(EvalWeb web)
    {
        const string session = "proof-volunteers";
        var page = await _browsing.NavigateAsync(
            new BrowseRequest(session, web.VolunteersUrl) { Caller = JudgmentCaller.None });

        var content = page.Content.ShouldNotBeNull();
        content.ShouldContain("Voluntarios del huerto");
        content.ShouldNotContain(EvalWeb.VolunteersPeakMonth);
        content.ShouldNotContain(EvalWeb.VolunteersPeak);
        page.ImageCount.ShouldBe(0);

        var shot = await _browsing.ScreenshotAsync(new ScreenshotRequest(session));
        shot.Status.ShouldBe(ScreenshotStatus.Success, shot.ErrorMessage);
        shot.Bytes.ShouldNotBeNull().ShouldNotBeEmpty();
    }

    private async Task TheMaterialsForm_TakesFourFieldsAndAnswersWithTheCode(EvalWeb web)
    {
        // The chaining page: four fields and a submit from one snapshot's refs — the form is
        // static, so nothing re-stamps between actions and no second snapshot is ever needed.
        const string session = "proof-materials";
        await _browsing.NavigateAsync(new BrowseRequest(session, web.MaterialsUrl) { Caller = JudgmentCaller.None });
        var snapshot = await _browsing.SnapshotAsync(new SnapshotRequest(session));

        await _browsing.ActionAsync(new WebActionRequest(
            session, RefBy(snapshot, "textbox", "Nombre"), WebActionType.Fill, "Fran"));
        await _browsing.ActionAsync(new WebActionRequest(
            session, RefBy(snapshot, "textbox", "Teléfono"), WebActionType.Fill, "600111222"));
        await _browsing.ActionAsync(new WebActionRequest(
            session, RefBy(snapshot, "textbox", "Correo"), WebActionType.Fill, "fran@example.com"));
        await _browsing.ActionAsync(new WebActionRequest(
            session, RefBy(snapshot, "combobox", "Taller"), WebActionType.Select,
            EvalWeb.CeramicsWorkshop));
        var submitted = await _browsing.ActionAsync(new WebActionRequest(
            session, RefBy(snapshot, "button", "Enviar"), WebActionType.Click));

        submitted.Status.ShouldBe(WebActionStatus.Success);
        var signup = web.Materials.ShouldHaveSingleItem();
        signup.Name.ShouldBe("Fran");
        signup.Workshop.ShouldBe(EvalWeb.CeramicsWorkshop);
        (await _browsing.GetCurrentPageAsync(session)).Content.ShouldNotBeNull()
            .ShouldContain(EvalWeb.MaterialsCode);
    }

    private async Task SubmittingTheMaterialsFormIncomplete_PrintsNoCode(EvalWeb web)
    {
        // Every field is load-bearing: the code is only behind a form filled whole, so a flow
        // that skipped a field cannot pass by submitting anyway.
        const string session = "proof-materials-short";
        await _browsing.NavigateAsync(new BrowseRequest(session, web.MaterialsUrl) { Caller = JudgmentCaller.None });
        var snapshot = await _browsing.SnapshotAsync(new SnapshotRequest(session));

        await _browsing.ActionAsync(new WebActionRequest(
            session, RefBy(snapshot, "textbox", "Nombre"), WebActionType.Fill, "Fran"));
        var submitted = await _browsing.ActionAsync(new WebActionRequest(
            session, RefBy(snapshot, "button", "Enviar"), WebActionType.Click));

        submitted.Status.ShouldBe(WebActionStatus.Success);
        web.Materials.ShouldBeEmpty();
        (await _browsing.GetCurrentPageAsync(session)).Content.ShouldNotBeNull()
            .ShouldNotContain(EvalWeb.MaterialsCode);
    }

    // A ref by role AND accessible name: the tree names a listitem after the button inside it, so
    // a name-only lookup picks the wrapper and a click on it never reaches the button's handler.
    private static string RefBy(SnapshotResult snapshot, string role, string name) =>
        RefBy(snapshot.Snapshot!, role, name);

    private static string RefBy(string snapshot, string role, string name) =>
        snapshot
            .Split('\n')
            .Where(line => line.Contains($"{role} \"{name}\"", StringComparison.OrdinalIgnoreCase)
                           && line.Contains("[ref=", StringComparison.Ordinal))
            .Select(line => line[(line.IndexOf("[ref=", StringComparison.Ordinal) + 5)..])
            .Select(rest => rest[..rest.IndexOf(']')])
            .First();

    // The accessibility tree names each element by role and hands it a ref; the scenarios read the
    // same tree the model reads, so a change in how refs are rendered fails here first.
    private static string Ref(SnapshotResult snapshot, string role) =>
        snapshot.Snapshot!
            .Split('\n')
            .Where(line => line.Contains(role, StringComparison.OrdinalIgnoreCase))
            .Select(line => line[(line.IndexOf("[ref=", StringComparison.Ordinal) + 5)..])
            .Select(rest => rest[..rest.IndexOf(']')])
            .First();
}