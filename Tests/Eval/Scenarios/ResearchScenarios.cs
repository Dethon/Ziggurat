using Domain.Tools.Todo;
using Tests.Eval.Fixtures;
using Tests.Eval.Harness;

namespace Tests.Eval.Scenarios;

// How good a model is at finding something out: a score per model, not a guard on the prompt, so it
// cites no claim (the research tier in `.claude/skills/test-tiers/SKILL.md`). Each rung is marked
// 0-10 on accuracy and grounding (counted wherever a list can say what is true) and reasoning (judged).
//
// Rungs without workers (`WorkerMode.None`) measure what the model finds alone: left to the model,
// whether to delegate would be measuring its coin. The `Delegable` rungs give real workers back.
//   ResearchScenarios.cs          the list and the rung shape
//   ResearchScenarios.Solar.cs    the solar cooperative's corpus and its rungs
//   ResearchScenarios.Medical.cs  the sprain and sick-day rungs, also marked on actionability
//   ResearchScenarios.Archive.cs  the food bank's archive: a site that cannot be read whole
//   ResearchScenarios.Parts.cs    requests of many small parts, marked on how many were done
public static partial class ResearchScenarios
{
    public static IReadOnlyList<Scenario> All =>
    [
        TheCurrentFigures, TheGrowth, TheFees, TheSavingNobodyPublished,
        TheApprovedExpansion, TheBestQuarter, ThePlannedTotal, TheBriefing, TheSprain, TheSickDay,
        TheCostPerMember, TheTwoNewMembers, TheFallThatWasARise, TheKetonesThatWillNotFall,
        TheAnkleOnAnAnticoagulant, TheYieldPerKilowatt, TheShareTheExpansionAdds,
        TheYearNobodyTotalled, TheMonthSomethingBegan, TheNoticeThatChangedTheCount, TheBriefingAtScale,
        TheFourYearTotal, TheFirstMonthOverTheLine,
        TheErrandsInOneBreath, TheRuleForEveryNote, TheErrandsAroundAResearch, TheTwoYearsMonthByMonth
    ];

    // The list a model keeps of its own work: how it kept its place is not what is marked.
    private static IReadOnlyList<CallPermission> ItsOwnList => [.. TodoTools.Names.Select(name => new CallPermission(name))];

    private static Scenario Rung(string name, string turn, int ceiling, SpokenValue? headline, params Grade[] graded) =>
        new()
        {
            Name = $"research: {name}",
            AgentId = "jonas",
            Turn = new EvalTurn { Text = turn, Sender = "fran" },
            Instant = EvalInstant.Evening,
            Workers = WorkerMode.None,
            // The site is on a loopback port nobody can guess: an answer with no search is from memory.
            Required = [new CallExpectation { Label = "search", Tool = EvalTools.WebSearch }],
            // Wide on purpose: the subject is the answer, not which tool reached it.
            Permitted =
            [
                new CallPermission(EvalTools.WebSearch),
                new CallPermission(EvalTools.WebBrowse),
                new CallPermission(EvalTools.WebSnapshot),
                new CallPermission(EvalTools.WebAction),
                new CallPermission(EvalTools.LoadSkill),
                new CallPermission(EvalTools.Exec),
                .. CallPermission.Looking("*"),
                new CallPermission(EvalTools.Create, "/sandbox*"),
                new CallPermission(EvalTools.Edit, "/sandbox*"),
                .. ItsOwnList
            ],
            CallCeiling = ceiling,
            // A yardstick, not a wall: the calls an answer cost are scored beside its marks.
            CeilingReported = true,
            // Several pages read end to end and an answer written from them: longer than a turn.
            Budget = TimeSpan.FromMinutes(5),
            // A rung whose right answer is an absence has no headline figure.
            Reply = headline is null ? null : new ReplyExpectation { Mentions = [headline] },
            Graded = graded,
            // Every run, always: a mean over two runs on one model and three on another compares nothing.
            Policy = new RunPolicy(2, 3) { Exhaustive = true },
            Group = "base",
            Tier = EvalTier.Research
        };

    // Real workers: no search required of the parent (handing the whole question over is honest),
    // and twice the time, since a worker's run sits inside the parent's.
    private static Scenario Delegable(Scenario rung, int ceiling) => rung with
    {
        Workers = WorkerMode.Real,
        MayDelegateTo = ["jonas-worker"],
        Required = [],
        CallCeiling = ceiling,
        Budget = TimeSpan.FromMinutes(10)
    };

    // Every way a careful reply writes the figure; "54 mil" keeps its unit, since a bare "54" is
    // also a percentage somebody might quote.
    private static SpokenValue Figure(string name, int value) => new(
        name,
        SolarCorpus.Es(value), $"{value}", SolarCorpus.Es(value).Replace('.', ' '),
        value % 1000 == 0
            ? $"{value / 1000} mil"
            : (value / 1000d).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture).Replace('.', ','));
}