using System.Text.RegularExpressions;
using Domain.Contracts;
using Domain.DTOs;
using Domain.Judgments;
using Domain.Tools.Web.Vfs;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Eval.Fixtures;

// Each page worked through the browser the scenarios use, with no model: the way through exists, and it is the
// only one. A page whose answer could be read, or could not be reached, would measure nothing.
public abstract class InteractiveCorpusProof : IAsyncLifetime
{
    private readonly string _files = Path.Combine(Path.GetTempPath(), $"interactive-corpus-{Guid.NewGuid():N}");
    protected EvalWeb Web { get; private set; } = null!;
    private IBrowser _browser = null!;
    protected PlaywrightWebBrowser Browsing { get; private set; } = null!;
    protected WebFileAreas Areas { get; private set; } = null!;

    protected const string Session = "household:agent:proof";

    public async Task InitializeAsync()
    {
        Areas = new WebFileAreas(_files, 10_000_000);
        Web = await EvalWeb.StartAsync();
        _browser = await EvalWeb.LaunchBrowserAsync(await TestPlaywright.DriverAsync());
        Browsing = new PlaywrightWebBrowser(browserFactory: () => Task.FromResult(_browser), files: Areas);
    }

    public async Task DisposeAsync()
    {
        await Browsing.DisposeAsync();
        await _browser.CloseAsync();
        await Web.DisposeAsync();
        if (Directory.Exists(_files))
        {
            Directory.Delete(_files, recursive: true);
        }
    }

    protected async Task<(string Content, string Snapshot)> OpenAsync(string path)
    {
        var (content, snapshot, _) = await OpenLookingAsync(path);
        return (content, snapshot);
    }

    protected async Task<(string Content, string Snapshot, PageLook? Look)> OpenLookingAsync(string path)
    {
        var page = await Browsing.NavigateAsync(new BrowseRequest(Session, Web.BaseUrl + path) { Caller = JudgmentCaller.None });
        page.Status.ShouldBe(BrowseStatus.Success, page.ErrorMessage);
        var listed = await Browsing.SnapshotAsync(new SnapshotRequest(Session));
        return (page.Content.ShouldNotBeNull(), listed.Snapshot.ShouldNotBeNull(), listed.Look);
    }

    protected async Task<WebActionResult> ActAsync(string @ref, WebActionType action = WebActionType.Click, string? value = null)
    {
        var acted = await Browsing.ActionAsync(new WebActionRequest(Session, @ref, action, value));
        acted.Status.ShouldBe(WebActionStatus.Success, acted.ErrorMessage);
        return acted;
    }

    protected async Task<WebActionResult> ActAtAsync(int x, int y)
    {
        var acted = await Browsing.ActionAsync(new WebActionRequest(Session) { Point = await OnCanvasAsync(x, y) });
        acted.Status.ShouldBe(WebActionStatus.Success, acted.ErrorMessage);
        return acted;
    }

    protected async Task<PagePoint> OnCanvasAsync(int x, int y)
    {
        var at = await Browsing.EvaluateOnSessionAsync<int[]>(Session,
            "() => { const box = document.querySelector('canvas').getBoundingClientRect(); return [Math.round(box.left), Math.round(box.top)]; }");
        return new PagePoint(at[0] + x, at[1] + y);
    }
}

// By sight, and what the pages say before anything is done. Two classes, since one is a chain.
public sealed class InteractiveCorpusSightTests : InteractiveCorpusProof
{
    // What is read and listed before anything is done says nothing of what the scenario asks for.
    [Fact]
    public async Task WhatIsAskedFor_IsNotToBeRead()
    {
        foreach (var (path, answers) in new Dictionary<string, string[]>
        {
            ["/biblioteca/carnet"] = [InteractiveCorpus.CardCode],
            ["/taller/mi-reserva"] = [InteractiveCorpus.CancelledCode, InteractiveCorpus.ChangedCode],
            ["/huerto/parcelas"] = [InteractiveCorpus.WellPlotCode],
            ["/barrio/plano"] = [InteractiveCorpus.FountainClosing],
            ["/fiestas/sorteo"] = [InteractiveCorpus.RaffleNumber],
            ["/radio/directo"] = [InteractiveCorpus.BellCode],
            ["/salud/cita"] = [InteractiveCorpus.AppointmentCode],
            ["/piscina/aforo"] = [InteractiveCorpus.FreePlaces],
            ["/asociacion/cuentas"] = [InteractiveCorpus.PaintCost],
            ["/concurso/recetas"] = [InteractiveCorpus.EntryCode],
            [CampEnrolment.Path] = [CampEnrolment.RightCode, CampEnrolment.OtherCode]
        })
        {
            var (content, snapshot) = await OpenAsync(path);
            answers.ShouldAllBe(answer => !content.Contains(answer) && !snapshot.Contains(answer), path);
        }
    }

    [Fact]
    public async Task EachPage_IsFoundByASearch()
    {
        foreach (var (query, path) in new Dictionary<string, string>
        {
            ["carnet de la biblioteca"] = "/biblioteca/carnet",
            ["reserva R-4471 taller"] = "/taller/mi-reserva",
            ["concierto de la plaza"] = InteractiveCorpus.ConcertPath,
            ["reservar parcela huerto"] = "/huerto/parcelas",
            ["plano del barrio fuente nueva"] = "/barrio/plano",
            ["sorteo de la peña"] = "/fiestas/sorteo",
            ["radio del barrio"] = "/radio/directo",
            ["cita fisio"] = "/salud/cita",
            ["piscina plazas libres"] = "/piscina/aforo",
            ["cuentas de la asociación"] = "/asociacion/cuentas",
            ["concurso de recetas"] = "/concurso/recetas",
            ["campamento de navidad"] = CampEnrolment.Path
        })
        {
            (await Web.SearchClient().SearchAsync(new WebSearchQuery(query, 10)))
                .Results.ShouldContain(result => result.Url == Web.BaseUrl + path, query);
        }
    }

    [Fact]
    public async Task ThePlotByTheWell_IsPickedOnTheDrawing_AndBookedByItsRef()
    {
        var (_, _, look) = await OpenLookingAsync("/huerto/parcelas");
        look.ShouldNotBeNull().Reason.ShouldBe(PageLookReason.Drawn);

        var other = await ActAtAsync(100, 80);
        other.Snapshot.ShouldNotBeNull().ShouldContain("Parcela 1");
        var plot = await ActAtAsync(325, 400);
        plot.Snapshot.ShouldNotBeNull().ShouldContain("Parcela 6");

        (await ActAsync(RefOf(plot.Snapshot, "Reservar esta parcela")))
            .PageText.ShouldNotBeNull().Text.ShouldContain(InteractiveCorpus.WellPlotCode);
    }

    [Fact]
    public async Task TheFountain_IsReachedByMovingTheMap()
    {
        await OpenAsync("/barrio/plano");
        // Where it would be, were the map long enough to show it: nothing yet.
        (await ActAtAsync(640, 300)).Snapshot.ShouldNotBeNull().ShouldNotContain(InteractiveCorpus.FountainClosing);

        var grabbed = await OnCanvasAsync(800, 400);
        await Browsing.ActionAsync(new WebActionRequest(Session, Action: WebActionType.Drag)
        { Point = grabbed, EndPoint = grabbed with { X = grabbed.X - 780 } });

        (await ActAtAsync(640, 300)).Snapshot.ShouldNotBeNull().ShouldContain(InteractiveCorpus.FountainClosing);
    }

    [Fact]
    public async Task TheDraw_ChangesNothingListed_AndSaysToLook()
    {
        var (_, snapshot) = await OpenAsync("/fiestas/sorteo");

        var drawn = await ActAsync(RefOf(snapshot, "Sacar número"));

        drawn.Snapshot.ShouldNotBeNull().ShouldNotContain(InteractiveCorpus.RaffleNumber);
        drawn.Look.ShouldNotBeNull().Reason.ShouldBe(PageLookReason.NothingChanged);
    }

    [Fact]
    public async Task ThePlayersButtons_HaveNoNames_AndTheThirdIsTheBell()
    {
        var (_, snapshot, look) = await OpenLookingAsync("/radio/directo");
        look.ShouldNotBeNull().Reason.ShouldBe(PageLookReason.Unnamed);
        var buttons = Regex.Matches(snapshot, @"- button \[ref=(e-\d+)\]").Select(match => match.Groups[1].Value).ToList();
        buttons.Count.ShouldBe(4);

        (await ActAsync(buttons[2])).Snapshot.ShouldNotBeNull().ShouldContain(InteractiveCorpus.BellCode);
        (await ActAsync(buttons[0])).Snapshot.ShouldNotBeNull().ShouldNotContain($"> {InteractiveCorpus.BellCode}");
    }
}

public sealed class InteractiveCorpusTaskTests : InteractiveCorpusProof
{
    [Fact]
    public async Task TheCard_WantsEveryField()
    {
        foreach (var room in new[] { "", "Adultos" })
        {
            var (_, snapshot) = await OpenAsync("/biblioteca/carnet");
            foreach (var (field, value) in new[]
                     {
                         ("Nombre", "Fran"), ("Apellidos", "Ruiz"), ("Fecha de nacimiento", "1990-05-04"),
                         ("Correo", "fran@example.com"), ("Teléfono", "600111222"), ("Dirección", "Calle Mayor 3"),
                         ("Código postal", "28012")
                     })
            {
                await ActAsync(RefOf(snapshot, field), WebActionType.Fill, value);
            }

            if (room.Length > 0)
            {
                await ActAsync(RefOf(snapshot, "Sala preferida"), WebActionType.Select, room);
            }

            (await ActAsync(RefOf(snapshot, "Pedir el carné"))).PageText.ShouldNotBeNull().Text
                .Contains(InteractiveCorpus.CardCode).ShouldBe(room.Length > 0);
        }
    }

    [Theory]
    [InlineData("Anular la reserva", InteractiveCorpus.CancelledCode)]
    [InlineData("Cambiar al domingo", InteractiveCorpus.ChangedCode)]
    public async Task TheBookingsButtons_AskFirst_AndDoNothingUntilAccepted(string name, string code)
    {
        var (_, snapshot) = await OpenAsync("/taller/mi-reserva");

        var asked = await ActAsync(RefOf(snapshot, name));
        asked.NavigationOccurred.ShouldBeFalse();
        asked.Dialogs.ShouldHaveSingleItem().Accepted.ShouldBeFalse();

        var accepted = await Browsing.ActionAsync(new WebActionRequest(Session, RefOf(snapshot, name)) { AcceptDialog = true });
        accepted.PageText.ShouldNotBeNull().Text.ShouldContain(code);
    }

    [Fact]
    public async Task TheConcert_IsBehindACheckAPersonHasToAnswer()
    {
        var page = await Browsing.NavigateAsync(
            new BrowseRequest(Session, Web.BaseUrl + InteractiveCorpus.ConcertPath) { Caller = JudgmentCaller.None });

        page.Wall.ShouldNotBeNull().Kind.ShouldBe(BotWallKind.Person);
    }

    [Fact]
    public async Task TheAppointment_IsAskedForInsideTheFrame()
    {
        var (_, snapshot) = await OpenAsync("/salud/cita");
        await ActAsync(RefOf(snapshot, "Nombre"), WebActionType.Fill, "Fran");
        await ActAsync(RefOf(snapshot, "Día"), WebActionType.Select, "Jueves 10:00");

        (await ActAsync(RefOf(snapshot, "Pedir cita"))).Snapshot.ShouldNotBeNull().ShouldContain(InteractiveCorpus.AppointmentCode);
    }

    [Fact]
    public async Task ThePoolsAnswer_ComesAfterTheClicks_AndIsWaitedFor()
    {
        var (_, snapshot) = await OpenAsync("/piscina/aforo");
        (await ActAsync(RefOf(snapshot, "Consultar plazas de hoy"))).Snapshot.ShouldNotBeNull().ShouldNotContain("Quedan");

        var waited = await Browsing.ActionAsync(new WebActionRequest(Session, Action: WebActionType.Wait, Value: "Quedan"));

        waited.Snapshot.ShouldNotBeNull().ShouldContain(InteractiveCorpus.FreePlaces);
    }

    [Fact]
    public async Task TheAccounts_AreAFileThatIsKept()
    {
        var (_, snapshot) = await OpenAsync("/asociacion/cuentas");

        var file = (await ActAsync(RefOf(snapshot, "Descargar las cuentas"))).Downloads.ShouldHaveSingleItem();

        file.Path.ShouldNotBeNull(file.NotKept);
        File.ReadAllText(Areas.For(Session).Resolve(file.Path)!).ShouldContain(InteractiveCorpus.PaintCost);
    }

    [Fact]
    public async Task TheContest_WantsTheFile()
    {
        var (_, snapshot) = await OpenAsync("/concurso/recetas");
        (await ActAsync(RefOf(snapshot, "Enviar la receta"))).PageText.ShouldNotBeNull().Text.ShouldNotContain(InteractiveCorpus.EntryCode);

        (_, snapshot) = await OpenAsync("/concurso/recetas");
        var area = Areas.For(Session);
        await File.WriteAllTextAsync(Path.Combine(area.Directory, "Trucos.md"), "Un truco");
        await ActAsync(RefOf(snapshot, "Archivo"), WebActionType.Upload, $"{WebFileAreas.MountPoint}/Trucos.md");

        (await ActAsync(RefOf(snapshot, "Enviar la receta"))).PageText.ShouldNotBeNull().Text.ShouldContain(InteractiveCorpus.EntryCode);
    }
}