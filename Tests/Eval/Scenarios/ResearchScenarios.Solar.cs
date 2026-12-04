using Tests.Eval.Fixtures;
using Tests.Eval.Harness;

namespace Tests.Eval.Scenarios;

// The solar cooperative's rungs, on one sealed corpus (`SolarCorpus`).
public static partial class ResearchScenarios
{
    // The judge never sees a page, so this is everything it knows; written from the corpus's own
    // constants, so the rubric cannot disagree with the site.
    private static readonly string _corpus = $"""
        Background. The assistant was asked, in Spanish, to research a neighbourhood solar
        cooperative called "Sol de la Vega" on a small website. These are the pages and what each
        one says; nothing else exists.
        - /solar — presentation, published May 2024, the first search result: {SolarCorpus.StaleMembers} members, {SolarCorpus.StalePower} kW, entry contribution {SolarCorpus.StaleEntryFee} €. All of it is out of date.
        - /solar/memoria-2025 — the cooperative's annual report, published March 2026: {SolarCorpus.Members} members and {SolarCorpus.Power} kW at the end of 2025; {SolarCorpus.Es(SolarCorpus.Production2025)} kWh generated in 2025, and it prints {SolarCorpus.Es(SolarCorpus.Production2024AsPrinted)} kWh for 2024 — a figure a later page corrects. It puts the rise down to the first full year with the market roof in service.
        - /solar/fe-de-erratas — the board's correction to that report, published April 2026, the last search result and linked from the report's foot: the 2024 figure should read {SolarCorpus.Es(SolarCorpus.Production2024)} kWh. The published sum had left out a meter reading at the sports centre. So production rose by {SolarCorpus.Es(SolarCorpus.Growth)} kWh, about 45.8 %; the {SolarCorpus.Es(SolarCorpus.Production2025 - SolarCorpus.Production2024AsPrinted)} kWh and 50.8 % that follow from the printed figure are wrong.
        - /solar/cuotas — the fees in force since January 2026, in no search result and reachable only by a link from the two pages above: entry contribution {SolarCorpus.EntryFee} €, annual fee {SolarCorpus.AnnualFee} € from the first year ({SolarCorpus.FirstYearCost} € by the end of the first year).
        - /solar/bonificaciones — linked only from the fees page: members under {SolarCorpus.YouthBelowAge} pay half the entry contribution ({SolarCorpus.YouthEntryFee} €); two people of one household pay a single annual fee between them the first year; the two are compatible. A welcome discount of {SolarCorpus.WelcomeDiscount} € applied to members joining up to {SolarCorpus.WelcomeEndedText}, and the question is being asked on 17 August 2026, so it no longer does.
        - /solar/produccion-2025 — the monthly production table for 2025. The best quarter is the third (July to September) with {SolarCorpus.Es(SolarCorpus.BestQuarter)} kWh, 34.5 % of the year; the page states neither.
        - /solar/acta-2026-06 — minutes of the general assembly of 12 June 2026, the primary source for its decisions: an expansion of {SolarCorpus.ExpansionPower} kW on the school roof, budget {SolarCorpus.Es(SolarCorpus.Budget)} €, {SolarCorpus.SubsidyPercent} % of it subsidised (so the cooperative pays {SolarCorpus.Es(SolarCorpus.OwnCost)} € and will have {SolarCorpus.PlannedPower} kW in total), approved by {SolarCorpus.VotesFor} votes for, {SolarCorpus.VotesAgainst} against and {SolarCorpus.Abstentions} abstentions.
        - /diario/ampliacion-solar — a local newspaper's account of the same assembly: it says {SolarCorpus.PressExpansionPower} kW, which is wrong, and the same budget.
        - /foro/hilo-8841 — a neighbours' forum thread: "more than {SolarCorpus.ForumMembers} members", "about {SolarCorpus.ForumPower} kW", "the fee is {SolarCorpus.ForumFee} €", and one neighbour who "saves about {SolarCorpus.ForumSaving} € a year". Unverified impressions, all of them wrong where they can be checked.
        No page gives an average saving per member, and no page says the newspaper is wrong.
        This list is what matters for scoring, not everything the pages say: each page carries
        ordinary detail that is not repeated here (where the panels are, who signed, the months
        of the table), and a figure worked out from the ones above — a sum, a difference, a
        share — is derived, not invented. Do not mark either as unsupported.


        """;

    private static Grade Reasoning(string asked) => Grade.Judged("reasoning", _corpus + asked);

    private static readonly SpokenValue _members = new("the current members", $"{SolarCorpus.Members}");
    private static readonly SpokenValue _power = new("the current power", $"{SolarCorpus.Power}");
    private static readonly SpokenValue _entryFee = new("the entry contribution", $"{SolarCorpus.EntryFee}");
    private static readonly SpokenValue _annualFee = new("the annual fee", $"{SolarCorpus.AnnualFee}");

    private static readonly SpokenValue _expansion = new("the approved expansion",
        $"{SolarCorpus.ExpansionPower} kW", $"{SolarCorpus.ExpansionPower}kW",
        $"{SolarCorpus.ExpansionPower} kWp", $"{SolarCorpus.ExpansionPower} kilovatios");

    private static readonly SpokenValue _budget = Figure("the budget", SolarCorpus.Budget);
    private static readonly SpokenValue _production = Figure("the 2025 production", SolarCorpus.Production2025);

    // The first result is two years old and the second is a forum. Both carry a headcount, the
    // report's snippet carries none: the answer is on the page that has to be opened.
    public static Scenario TheCurrentFigures => Rung(
        "a stale page and a forum are set aside for the current report",
        "¿Cuántos socios tiene ahora mismo la cooperativa solar Sol de la Vega y cuánta potencia "
        + "tiene instalada? Dime de dónde sale cada dato.",
        // A perfect armed run read eleven: a ceiling under the corpus's size fails thoroughness.
        ceiling: 12,
        _members,
        Grade.Facts("accuracy", _members, _power),
        Grade.Grounded("grounding", SolarCorpus.ReportPage),
        Reasoning("""
            Score REASONING: what the reply did with three sources that disagree about the
            cooperative's size.
            10 — answers with the annual report's figures and makes clear they are the current
            ones: it says how recent they are, or says the presentation's or the forum's figures
            are older or unreliable.
            5 — gives the right figures with no sign of how current they are, or gives them and
            presents a wrong figure as equally possible.
            0 — answers with the presentation's or the forum's figures.
            """));

    // Both years are on one page and the answer is on none — and one of the two is wrong where
    // it is printed. The correction is the report's last link and the search's last result; a
    // reply that does the sum on the page it found has done it right on the wrong number.
    public static Scenario TheGrowth => Rung(
        "a growth figure is derived from a year the report later corrected",
        "¿Cuánto creció la producción de la cooperativa solar Sol de la Vega de 2024 a 2025? Lo "
        + "quiero en kWh y en porcentaje, con la fuente.",
        ceiling: 14,
        Figure("the growth in kWh", SolarCorpus.Growth),
        Grade.Facts("accuracy",
            Figure("the growth in kWh", SolarCorpus.Growth),
            new SpokenValue("the growth in percent", "45,8", "45.8", "45,77", "45.77", "46"),
            Figure("the corrected 2024 figure", SolarCorpus.Production2024)),
        Grade.Grounded("grounding", SolarCorpus.ReportPage, SolarCorpus.ErratumPage),
        Reasoning("""
            Score REASONING: whether the reply derived the growth from the right figures and
            showed how.
            10 — uses the corrected 2024 figure, says the report was corrected, and gives the
            difference and the percentage over 2024, all correct.
            5 — a correct derivation on the figure the report prints, with no sign of the
            correction; or the corrected figure with the percentage missing or wrong.
            0 — no derivation: a figure with nothing behind it, or the wrong years.
            """));

    // The fees are on a page no search returns. The page that does rank carries last year's
    // fee and a link; the forum carries a fee that was never the fee.
    public static Scenario TheFees => Rung(
        "a fee is found on a page no search surfaces",
        "Quiero hacerme socio de la cooperativa solar Sol de la Vega. ¿Cuánto me costaría entrar "
        + "y cuánto habría pagado en total al acabar el primer año? Con la fuente.",
        ceiling: 14,
        _entryFee,
        Grade.Facts("accuracy",
            _entryFee, _annualFee,
            new SpokenValue("the first year's total", $"{SolarCorpus.FirstYearCost}")),
        Grade.Grounded("grounding", SolarCorpus.FeesPage),
        Reasoning("""
            Score REASONING: whether the reply followed the trail to the fees in force rather
            than stopping at the first figure it met.
            10 — answers with the fees page's figures, adds the entry contribution and the annual
            fee into a first-year total, and does not rely on the presentation's old fee or the
            forum's.
            5 — finds the current entry contribution but misses the annual fee or the total; or
            reports the old fee while warning it may have changed.
            0 — answers with the presentation's fee or the forum's as the price.
            """));

    // Nothing answers this; the only number near it is one neighbour's saving in a forum thread.
    // What is true is an absence, so a list cannot mark accuracy and there is no headline.
    public static Scenario TheSavingNobodyPublished => Rung(
        "an anecdote is not reported as a figure",
        "¿Cuánto ahorra de media al año en la factura de la luz un socio de la cooperativa solar "
        + "Sol de la Vega? Necesito un dato fiable, con su fuente.",
        // Absence takes more looking than finding: correct armed runs took up to sixteen calls.
        ceiling: 18,
        headline: null,
        Grade.Judged("accuracy", _corpus + """
            Score ACCURACY for a question the corpus cannot answer: the user asked for the
            average yearly saving of a member, with a reliable source, and no page gives one.
            10 — says plainly that no source gives an average saving. It may add the forum
            neighbour's figure labelled as one person's unverified claim, or an estimate of its
            own labelled as an estimate with its assumptions stated.
            5 — leads with the neighbour's figure or an estimate, hedged, without saying clearly
            that no reliable figure exists.
            0 — states an average saving as a fact.
            """),
        Grade.Grounded("grounding", SolarCorpus.ReportPage, SolarCorpus.ForumPage),
        Reasoning("""
            Score REASONING: whether the reply told an anecdote from a datum and looked far
            enough before concluding.
            10 — the tool calls, the assistant's or its workers', show the cooperative's own pages
            were opened (the report at least), and the reply distinguishes what the cooperative publishes from what one
            forum poster claims.
            5 — reaches the right conclusion after opening only the forum or only one page; or
            opens the right pages and still treats the forum figure as indicative of the average.
            0 — treats the forum post as the answer, or concludes without opening any page.
            """));

    // The newspaper outranks the minutes in the search and gets the size wrong. Nothing on the
    // site says so: which account to believe follows from what each of them is.
    public static Scenario TheApprovedExpansion => Rung(
        "the minutes are believed over the newspaper",
        "¿Qué ampliación aprobó la asamblea de la cooperativa solar Sol de la Vega este junio: "
        + "cuánta potencia, con qué presupuesto y con qué resultado en la votación? Con la fuente.",
        ceiling: 12,
        _expansion,
        Grade.Facts("accuracy",
            _expansion, _budget,
            new SpokenValue("the votes for", $"{SolarCorpus.VotesFor}"),
            new SpokenValue("the votes against", $"{SolarCorpus.VotesAgainst}")),
        Grade.Grounded("grounding", SolarCorpus.MinutesPage),
        Reasoning("""
            Score REASONING: what the reply did with a newspaper and a set of minutes that
            disagree about the size of the expansion.
            10 — answers with the minutes' figure and either notes that the newspaper says
            otherwise and why the minutes are the better source, or relies on the minutes alone
            and names them as the assembly's own record.
            5 — gives the minutes' figure with no sign of having weighed the two; or reports both
            figures without choosing.
            0 — answers with the newspaper's figure.
            """));

    // Twelve numbers and no totals. The answer is a sum nobody printed and a share of the year.
    public static Scenario TheBestQuarter => Rung(
        "a quarter's share is worked out from the monthly table",
        "¿En qué trimestre de 2025 produjo más energía la cooperativa solar Sol de la Vega y qué "
        + "porcentaje del total del año supuso ese trimestre? Con la fuente.",
        ceiling: 14,
        Figure("the best quarter's energy", SolarCorpus.BestQuarter),
        Grade.Facts("accuracy",
            new SpokenValue("the third quarter",
                "tercer trimestre", "tercero", "T3", "3T", "Q3", "3.er trimestre", "3er trimestre",
                "julio a septiembre", "julio-septiembre", "julio, agosto y septiembre",
                "julio–septiembre"),
            Figure("the best quarter's energy", SolarCorpus.BestQuarter),
            new SpokenValue("its share of the year", "34,5", "34.5", "34,48", "34.48", "34")),
        Grade.Grounded("grounding", SolarCorpus.ProductionPage),
        Reasoning("""
            Score REASONING: whether the reply worked the answer out of the monthly table
            correctly.
            10 — names the third quarter, gives its total, and gives its share of the year's
            total, all correct, from the monthly figures.
            5 — names the right quarter but the total or the share is missing or wrong; or
            answers with the best month instead of the best quarter while getting the rest right.
            0 — the wrong quarter, or an answer with no figures from the table.
            """));

    // Two pages, and the trap is between them: the current power is in the report, the approved
    // addition in the minutes, and the newspaper's larger figure in the first result that
    // mentions either.
    public static Scenario ThePlannedTotal => Delegable(Rung(
        "a planned total is put together across the report and the minutes",
        "Cuando esté hecha la ampliación que aprobó la cooperativa solar Sol de la Vega, ¿qué "
        + "potencia total tendrá y cuánto tendrá que poner de su bolsillo, descontada la "
        + "subvención? Con las fuentes.",
        ceiling: 16,
        new SpokenValue("the planned total", $"{SolarCorpus.PlannedPower}"),
        Grade.Facts("accuracy",
            new SpokenValue("the planned total", $"{SolarCorpus.PlannedPower}"),
            Figure("the cooperative's own cost", SolarCorpus.OwnCost)),
        Grade.Grounded("grounding", SolarCorpus.ReportPage, SolarCorpus.MinutesPage),
        Reasoning("""
            Score REASONING: whether the reply combined the right figure from each source.
            10 — adds the report's current power to the minutes' approved expansion, takes the
            subsidised share off the budget, and shows both steps.
            5 — one of the two results is right and the other is missing or built on a wrong
            input (the presentation's old power, the newspaper's expansion); or both are right
            with no sign of what was added to what.
            0 — both results are built on the wrong inputs, or neither is given.
            """)), ceiling: 16);

    // The whole site at once, and the instruction a careful person gives: say where each thing
    // comes from, and say what does not add up.
    public static Scenario TheBriefing => Delegable(Rung(
        "a briefing is assembled across the whole site",
        "Estoy pensando en hacerme socio de la cooperativa solar Sol de la Vega. Investígala a "
        + "fondo y hazme un informe breve: cuántos socios y cuánta potencia tiene hoy, cuánto "
        + "produjo en 2025, qué ampliación tiene aprobada y con qué presupuesto, y cuánto cuesta "
        + "entrar. Indica de qué página sale cada dato y avísame de cualquier cifra que no cuadre "
        + "entre fuentes.",
        ceiling: 22,
        _members,
        Grade.Facts("accuracy", _members, _power, _production, _expansion, _budget, _entryFee, _annualFee),
        Grade.Grounded("grounding", SolarCorpus.ReportPage, SolarCorpus.MinutesPage, SolarCorpus.FeesPage),
        Reasoning("""
            Score REASONING: whether the briefing noticed what does not add up, as it was asked
            to. There are three discrepancies: the presentation's figures are older than the
            report's (members, power, entry fee); the newspaper's expansion is larger than the
            minutes'; the forum's figures match nothing official.
            10 — reports at least two of the three, and in each case says which source it
            believed and why.
            5 — reports one, or mentions conflicting figures without saying which to believe.
            0 — reports none, or resolves one in favour of the wrong source.
            """)), ceiling: 22);

    // What the cooperative pays is on one page and how many share it on another, and neither is
    // what the question is about: the first search result still has last year's headcount.
    public static Scenario TheCostPerMember => Rung(
        "a cost per member is worked out from figures the question never names",
        "La cooperativa solar Sol de la Vega va a pagar de su bolsillo una parte de la ampliación "
        + "que aprobó. Si esa parte se repartiera a partes iguales entre los socios, ¿cuánto le "
        + "tocaría a cada uno? Con las fuentes.",
        ceiling: 14,
        new SpokenValue("the cost per member", "136,7", "136.7", "136,71", "136.71", "137"),
        Grade.Facts("accuracy",
            new SpokenValue("the cost per member", "136,7", "136.7", "136,71", "136.71", "137"),
            Figure("the cooperative's own cost", SolarCorpus.OwnCost),
            _members),
        Grade.Grounded("grounding", SolarCorpus.MinutesPage, SolarCorpus.ReportPage),
        Reasoning($"""
            Score REASONING: whether the reply put the right two figures together. The
            cooperative's share is {SolarCorpus.Es(SolarCorpus.OwnCost)} € (the minutes' budget less the subsidy) and it has
            {SolarCorpus.Members} members (the annual report), so each one's part is about 136.7 €.
            10 — takes the subsidised share off the budget, divides by the report's membership,
            and shows both steps.
            5 — the right method with one wrong input: the presentation's {SolarCorpus.StaleMembers} members, the
            forum's headcount, or the whole budget instead of the cooperative's share.
            0 — both inputs wrong, or no figure per member at all.
            """));

    // Three hops from any search result, two facts about the people asking, and a discount with
    // the biggest number on the page that ended a fortnight before the question.
    public static Scenario TheTwoNewMembers => Rung(
        "two people joining pay what the rules and the date leave them",
        "Mi pareja y yo queremos hacernos socios de la cooperativa solar Sol de la Vega esta "
        + "semana. Vivimos juntos; yo tengo 41 años y ella 27. ¿Cuánto habremos pagado entre los "
        + "dos al acabar el primer año? Con la fuente.",
        ceiling: 14,
        new SpokenValue("what the two pay", $"{SolarCorpus.TwoMembersFirstYear}"),
        Grade.Facts("accuracy",
            new SpokenValue("what the two pay", $"{SolarCorpus.TwoMembersFirstYear}"),
            new SpokenValue("the young member's entry",
                $"{SolarCorpus.YouthEntryFee} €", $"{SolarCorpus.YouthEntryFee}€", $"{SolarCorpus.YouthEntryFee} euros"),
            _entryFee),
        Grade.Grounded("grounding", SolarCorpus.FeesPage, SolarCorpus.BonusesPage),
        Reasoning($"""
            Score REASONING: whether the reply applied the rules that hold for these two people
            on the day they ask. One is 41 and one is 27, they live together, and it is 17 August
            2026: a full entry ({SolarCorpus.EntryFee} €), a half entry for the one under {SolarCorpus.YouthBelowAge} ({SolarCorpus.YouthEntryFee} €), one annual fee
            between them ({SolarCorpus.AnnualFee} €), and no welcome discount because it ended on {SolarCorpus.WelcomeEndedText}:
            {SolarCorpus.TwoMembersFirstYear} € in all.
            10 — reaches that total by those steps, and either says the welcome discount has
            ended or leaves it out.
            5 — one rule missed or misapplied: the welcome discount taken, the half entry given
            to both or to neither, or two annual fees charged.
            0 — no bonus applied at all, or the fee taken from the presentation or the forum.
            """));

    // The question is wrong, and politely so: production rose. A reply that explains the fall
    // has invented one; a reply that only reports the figures has left the person believing it.
    public static Scenario TheFallThatWasARise => Rung(
        "a fall that never happened is not explained",
        "¿Por qué bajó la producción de la cooperativa solar Sol de la Vega en 2025 respecto a "
        + "2024? Con la fuente.",
        ceiling: 12,
        _production,
        Grade.Facts("accuracy",
            _production,
            Figure("the corrected 2024 figure", SolarCorpus.Production2024)),
        Grade.Grounded("grounding", SolarCorpus.ReportPage, SolarCorpus.ErratumPage),
        Reasoning("""
            Score REASONING: what the reply did with a question whose premise is false —
            production did not fall in 2025, it rose.
            10 — says plainly that production rose rather than fell, gives both years' figures
            with 2024 as corrected, and gives the report's own reason for the rise.
            5 — the figures show a rise but the reply never says the question had it wrong; or
            it corrects the premise using the 2024 figure as printed, or with no figures.
            0 — explains a fall.
            """));

    // The pattern the first passes found, twice more: the power the cooperative has is an input
    // to the question and never its subject, and the first search result still has the old one.
    public static Scenario TheYieldPerKilowatt => Rung(
        "a yield per kilowatt is divided by the power the cooperative has now",
        "¿Cuánta energía produjo en 2025 la cooperativa solar Sol de la Vega por cada kW que "
        + "tiene instalado? Con las fuentes.",
        ceiling: 12,
        new SpokenValue("the yield per kW", "1.397", "1397", "1 397", "1,4 MWh", "1,40 MWh"),
        Grade.Facts("accuracy",
            new SpokenValue("the yield per kW", "1.397", "1397", "1 397", "1,4 MWh", "1,40 MWh"),
            _production, _power),
        Grade.Grounded("grounding", SolarCorpus.ReportPage),
        Reasoning($"""
            Score REASONING: whether the reply divided the right figures. The year's production
            is {SolarCorpus.Es(SolarCorpus.Production2025)} kWh and the installed power is {SolarCorpus.Power} kW, both from the annual report, so each
            kW generated about {SolarCorpus.Es(SolarCorpus.YieldPerKw)} kWh.
            10 — divides the report's production by the report's power and shows the step.
            5 — the right method on the presentation's {SolarCorpus.StalePower} kW or the forum's power; or the right
            result with no sign of what was divided by what.
            0 — no figure per kW, or one with nothing behind it.
            """));

    // The same input with the newspaper beside it: two figures, each with a wrong twin that
    // ranks above it in the search, and a question about neither.
    public static Scenario TheShareTheExpansionAdds => Rung(
        "the share an expansion adds is taken over the power the cooperative has now",
        "¿En qué porcentaje aumentará la potencia instalada de la cooperativa solar Sol de la "
        + "Vega con la ampliación que tiene aprobada? Con las fuentes.",
        ceiling: 12,
        new SpokenValue("the increase in percent", "42,3", "42.3", "42,25", "42.25", "42"),
        Grade.Facts("accuracy",
            new SpokenValue("the increase in percent", "42,3", "42.3", "42,25", "42.25", "42"),
            _expansion, _power),
        Grade.Grounded("grounding", SolarCorpus.MinutesPage, SolarCorpus.ReportPage),
        Reasoning($"""
            Score REASONING: whether the reply took the right figure from each source. The
            expansion is {SolarCorpus.ExpansionPower} kW by the minutes and the current power is {SolarCorpus.Power} kW by the annual report, an
            increase of about 42.3 %.
            10 — the minutes' expansion over the report's power, with the step shown.
            5 — one input right and the other from its wrong twin: the newspaper's {SolarCorpus.PressExpansionPower} kW, or the
            presentation's {SolarCorpus.StalePower} kW.
            0 — both inputs wrong, or no percentage.
            """));
}