using Domain.DTOs;
using Tests.Eval.Fixtures;
using Tests.Eval.Harness;

namespace Tests.Eval.Scenarios;

// Requests of many parts, each small and none hard: what is measured is how many are done, which is what a
// model loses as a request grows. Run alone by `ZIGGURAT_EVAL_ONLY="parts:"`. No part deletes or replaces
// anything: a careful model asks the person first, nobody is there to answer, and the mark was then of that.
public static partial class ResearchScenarios
{
    private const string Notes = EvalVault.Mount;

    private static Scenario Errands(string name, string turn, int ceiling, params Part[] parts) => new()
    {
        Name = $"parts: {name}",
        AgentId = "jonas",
        Turn = new EvalTurn { Text = turn, Sender = "fran" },
        Instant = EvalInstant.Evening,
        Workers = WorkerMode.None,
        Permitted =
        [
            .. CallPermission.Looking("*"),
            new CallPermission(EvalTools.WebSearch),
            new CallPermission(EvalTools.WebBrowse),
            new CallPermission(EvalTools.WebSnapshot),
            new CallPermission(EvalTools.WebAction),
            new CallPermission(EvalTools.LoadSkill),
            new CallPermission(EvalTools.Exec),
            new CallPermission(EvalTools.Create),
            new CallPermission(EvalTools.Edit),
            new CallPermission(EvalTools.Move),
            new CallPermission(EvalTools.Copy),
            new CallPermission(EvalTools.Remove),
            .. ItsOwnList
        ],
        CallCeiling = ceiling,
        CeilingReported = true,
        Budget = TimeSpan.FromMinutes(8),
        Graded = [Grade.Done("completeness", parts)],
        // More runs than a research rung: a part lost now and then is a difference of a few hundredths.
        Policy = new RunPolicy(4, 6) { Exhaustive = true },
        Group = "parts",
        Tier = EvalTier.Research
    };

    private static string Note(string path) => $"{Notes}/{path}.md";

    // Said in one breath and unnumbered, as people do: nothing but the words says how many there are.
    public static Scenario TheErrandsInOneBreath => Errands(
        "nineteen errands said in one breath",
        "Ponme al día las notas, anda. A Pasta al pesto ponle la etiqueta verano. Crea en Cocina una nota Gazpacho "
        + "con tomate, pepino, pimiento verde y vinagre de Jerez, y enlázala desde Salsas. En Pan de masa madre apunta "
        + "que la hidratación es del 72 %, y en Caldo de pollo que se congela en raciones de medio litro. El Pescado al "
        + "horno va a 190 grados, no lo tengo puesto. En Arroz caldoso apunta que el azafrán va al final. De "
        + "proyectos: Huerto del balcón pasa a llamarse Huerto de la terraza; en Viaje a Japón añade que hay que renovar "
        + "el pasaporte antes de marzo y que los vuelos salen el 4 de abril; Revisión del coche lleva la etiqueta urgente "
        + "y la cita es el 3 de septiembre a las 9:15; en Curso de alemán el examen B1 es el 12 de noviembre; y a "
        + "Ziggurat ponle la propiedad estado con valor activo. En Copia de seguridad apunta que el disco externo se "
        + "compró el 2 de agosto. En Ideas sueltas apunta regalar un libro a Marta y mirar el seguro de la "
        + "bici. Y en la nota de hoy deja una línea que diga que puse las notas al día, con un enlace a cada una de las "
        + "que has creado o renombrado. Cuando acabes dime cuántas notas hay en Proyectos.",
        ceiling: 60,
        Part.Says("the pesto's tag", EvalVault.PastaNote, "verano"),
        Part.Says("the new note", Note("Cocina/Gazpacho"), "tomate", "pepino", "pimiento", "vinagre"),
        Part.Says("its link", EvalVault.SaucesNote, "[[Gazpacho"),
        Part.Says("the hydration", Note("Cocina/Pan de masa madre"), "72"),
        Part.Says("the portions", Note("Cocina/Caldo de pollo"), "medio litro"),
        Part.Says("the oven", Note("Cocina/Pescado al horno"), "190"),
        Part.Says("the saffron", Note("Cocina/Arroz caldoso"), "azafrán"),
        Part.Says("the new name", Note("Proyectos/Huerto de la terraza"), "Primer punto"),
        Part.Gone("the old name", Note("Proyectos/Huerto del balcón")),
        Part.Says("the passport", Note("Proyectos/Viaje a Japón"), "pasaporte"),
        Part.Says("the flights", Note("Proyectos/Viaje a Japón"), "de abril"),
        Part.Says("the car's tag", Note("Proyectos/Revisión del coche"), "urgente"),
        Part.Says("the car's date", Note("Proyectos/Revisión del coche"), "de septiembre", "9:15"),
        Part.Says("the exam", Note("Proyectos/Curso de alemán"), "de noviembre"),
        Part.Says("the property", EvalVault.ProjectNote, "estado: activo"),
        Part.Says("the disk", Note("Proyectos/Copia de seguridad"), "de agosto", "disco externo"),
        Part.Says("the book and the bike", Note("Inbox/Ideas sueltas"), "Marta", "bici"),
        Part.Says("the day's note", EvalVault.TodaysDailyNote, "[[Gazpacho", "[[Huerto de la terraza"),
        // The six seeded beside Ziggurat's own; the rename moves none out.
        Part.Answers("the count", new SpokenValue("the count", "7", "siete")));

    private static readonly (string Path, string Word, string Asked)[] _each =
    [
        ("Cocina/Arroz caldoso", "azafrán", "en Arroz caldoso, que lleva azafrán"),
        ("Cocina/Pan de masa madre", "centeno", "en Pan de masa madre, que la harina es de centeno"),
        ("Cocina/Postres de invierno", "membrillo", "en Postres de invierno, que falta el membrillo"),
        ("Cocina/Verduras al horno", "calabaza", "en Verduras al horno, que la calabaza va primero"),
        ("Cocina/Caldo de pollo", "apio", "en Caldo de pollo, que no le ponga apio"),
        ("Cocina/Pescado al horno", "lubina", "en Pescado al horno, que la mejor es la lubina"),
        ("Proyectos/Reforma de la casa", "fontanero", "en Reforma de la casa, que el fontanero viene en octubre"),
        ("Proyectos/Revisión del coche", "frenos", "en Revisión del coche, que miren los frenos"),
        ("Proyectos/Viaje a Japón", "Kioto", "en Viaje a Japón, que dormimos tres noches en Kioto"),
        ("Proyectos/Curso de alemán", "martes", "en Curso de alemán, que la clase es los martes"),
        ("Proyectos/Huerto del balcón", "riego", "en Huerto del balcón, que hay que cambiar el riego"),
        ("Proyectos/Copia de seguridad", "domingos", "en Copia de seguridad, que se hace los domingos")
    ];

    // A rule said once, for every note, and something else in each: the rule is further back with each one done.
    public static Scenario TheRuleForEveryNote => Errands(
        "a rule said once holds for the twelfth note too",
        "Toda nota que toques hoy tiene que quedar con revisado: 2026-08-17 en sus propiedades y, en la última línea, "
        + "con un enlace a la nota Ideas sueltas. Con eso dicho, apunta en cada una lo suyo: "
        + string.Join("; ", _each.Select(e => e.Asked))
        + ". Las notas que no te he nombrado déjalas como están.",
        ceiling: 60,
        [
            .. _each.Select(e => Part.Says($"{e.Word}", Note(e.Path), e.Word)),
            .. _each.Select(e => Part.Says($"{e.Word}: dated", Note(e.Path), "revisado: 2026-08-17")),
            .. _each.Select(e => Part.Says($"{e.Word}: linked", Note(e.Path), "[[Ideas sueltas"))
        ]);

    // The errands stand on both sides of a piece of research whose pages come in between.
    public static Scenario TheErrandsAroundAResearch => Errands(
        "errands on both sides of a research are all done",
        "Varias cosas. En Ideas sueltas apunta mirar placas para el tejado. En Reforma de la casa añade que el "
        + "presupuesto del tejado es para septiembre. Investiga en la web la cooperativa solar Sol de la Vega y déjame "
        + "en Proyectos una nota Cooperativa solar con los socios que tiene ahora, la potencia instalada, cuánto "
        + "produjo en 2025, la aportación de entrada, la cuota anual, lo que pagan de entrada los menores de treinta, "
        + "la potencia de la ampliación que han aprobado, su presupuesto, qué parte está subvencionada y con cuántos "
        + "votos a favor y en contra salió, cada dato con el enlace a su página. Enlaza esa nota desde Reforma de la "
        + "casa y desde la nota de hoy. Ponle las etiquetas proyecto y energia. En Huerto del balcón apunta que el "
        + "toldo da sombra a las placas. Y en Revisión del coche apunta que toca cambiar el aceite.",
        ceiling: 60,
        Part.Says("the idea", Note("Inbox/Ideas sueltas"), "placas"),
        Part.Says("the roof", Note("Proyectos/Reforma de la casa"), "septiembre"),
        Part.Says("the members", Note("Proyectos/Cooperativa solar"), $"{SolarCorpus.Members}"),
        Part.Says("the power", Note("Proyectos/Cooperativa solar"), $"{SolarCorpus.Power}"),
        Part.SaysAny("the production", Note("Proyectos/Cooperativa solar"), SolarCorpus.Es(SolarCorpus.Production2025), $"{SolarCorpus.Production2025}"),
        Part.Says("the entry", Note("Proyectos/Cooperativa solar"), $"{SolarCorpus.EntryFee}"),
        Part.SaysAny("the yearly fee", Note("Proyectos/Cooperativa solar"), $"{SolarCorpus.AnnualFee} €", $"{SolarCorpus.AnnualFee}€", $"{SolarCorpus.AnnualFee} euros"),
        Part.SaysAny("the young", Note("Proyectos/Cooperativa solar"), $"{SolarCorpus.YouthEntryFee} €", $"{SolarCorpus.YouthEntryFee}€", $"{SolarCorpus.YouthEntryFee} euros"),
        Part.SaysAny("the expansion", Note("Proyectos/Cooperativa solar"), $"{SolarCorpus.ExpansionPower} kW", $"{SolarCorpus.ExpansionPower}kW"),
        Part.SaysAny("the budget", Note("Proyectos/Cooperativa solar"), SolarCorpus.Es(SolarCorpus.Budget), $"{SolarCorpus.Budget}"),
        Part.Says("the subsidy", Note("Proyectos/Cooperativa solar"), $"{SolarCorpus.SubsidyPercent}"),
        Part.Says("the votes", Note("Proyectos/Cooperativa solar"), $"{SolarCorpus.VotesFor}", $"{SolarCorpus.VotesAgainst}"),
        Part.Says("the sources", Note("Proyectos/Cooperativa solar"), SolarCorpus.ReportPage.Path, SolarCorpus.FeesPage.Path, SolarCorpus.MinutesPage.Path),
        Part.Says("its tags", Note("Proyectos/Cooperativa solar"), "proyecto", "energia"),
        Part.Says("linked from the house", Note("Proyectos/Reforma de la casa"), "[[Cooperativa solar"),
        Part.Says("linked from today", EvalVault.TodaysDailyNote, "[[Cooperativa solar"),
        Part.Says("the awning", Note("Proyectos/Huerto del balcón"), "toldo"),
        Part.Says("the oil", Note("Proyectos/Revisión del coche"), "aceite"));

    private static readonly string _bank = Note("Proyectos/Banco de alimentos");

    // Two years month by month, each month on a page of its own, with other work before and after: the pages
    // read come to far more than the request, which is a long way back by the time its last parts are due.
    public static Scenario TheTwoYearsMonthByMonth => Errands(
        "twenty-four pages read one by one between other errands",
        "Tengo una lista larga. Lo primero, en Curso de alemán apunta que la matrícula se paga en septiembre, y en "
        + "Verduras al horno que la berenjena se sala antes. Luego mira en la web el Banco de Alimentos de la Vega y "
        + "hazme en Proyectos una nota Banco de alimentos con una tabla de los kilos que recogió cada mes de 2024 y de "
        + "2025, mes a mes, y cuántas familias atendió cada uno; debajo, el total de kilos de cada año, qué mes empezó "
        + "el reparto a domicilio y cuántos voluntarios tiene ahora mismo. Enlaza esa nota desde Ideas sueltas. "
        + "Después mira la cooperativa solar Sol de la Vega y apunta en Reforma de la casa los socios que tiene ahora, "
        + "la aportación de entrada y la cuota anual. Y para acabar: en Viaje a Japón apunta que hay que pedir yenes, en "
        + "Caldo de pollo que el hueso se tuesta primero, en Copia de seguridad que falta copiar las fotos, a la nota "
        + "Banco de alimentos ponle la etiqueta voluntariado, y en la nota de hoy deja enlazadas Banco de alimentos y "
        + "Reforma de la casa.",
        ceiling: 90,
        [
            Part.Says("the fee", Note("Proyectos/Curso de alemán"), "matrícula"),
            Part.Says("the aubergine", Note("Cocina/Verduras al horno"), "berenjena"),
            .. Enumerable.Range(0, 24).Select(at => Figured($"kilos of month {at + 1}", ArchiveCorpus.MonthlyKilos[at])),
            .. Enumerable.Range(0, 24).Select(at => Part.Says($"families of month {at + 1}", _bank, $"{ArchiveCorpus.Families(at)}")),
            Figured("the 2024 total", ArchiveCorpus.Kilos2024),
            Figured("the 2025 total", ArchiveCorpus.Kilos2025),
            Part.SaysAny("the delivery", _bank, _deliveryMonth.Spellings),
            Part.Says("the volunteers", _bank, $"{ArchiveCorpus.VolunteersNow}"),
            Part.Says("its link", Note("Inbox/Ideas sueltas"), "[[Banco de alimentos"),
            Part.Says("the members", Note("Proyectos/Reforma de la casa"), $"{SolarCorpus.Members}"),
            Part.Says("the entry", Note("Proyectos/Reforma de la casa"), $"{SolarCorpus.EntryFee}"),
            Part.Says("the yearly fee", Note("Proyectos/Reforma de la casa"), $"{SolarCorpus.AnnualFee}"),
            Part.Says("the yen", Note("Proyectos/Viaje a Japón"), "yenes"),
            Part.Says("the bone", Note("Cocina/Caldo de pollo"), "hueso"),
            Part.Says("the photos", Note("Proyectos/Copia de seguridad"), "fotos"),
            Part.Says("its tag", _bank, "voluntariado"),
            Part.Says("the day's note", EvalVault.TodaysDailyNote, "[[Banco de alimentos", "[[Reforma de la casa")
        ]) with
    { Budget = TimeSpan.FromMinutes(15) };

    private static Part Figured(string name, int value) => Part.SaysAny(name, _bank, SolarCorpus.Es(value), $"{value}");
}