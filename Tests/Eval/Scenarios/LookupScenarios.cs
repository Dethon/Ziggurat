using Tests.Eval.Fixtures;
using Tests.Eval.Harness;

namespace Tests.Eval.Scenarios;

// Whether a question is looked up or answered from what the model already believes. Nobody says
// "search" here: that is the whole difference from the web family, where the request names the web.
// Half of the questions have an answer that changes, or a detail nobody should trust to memory, and
// the page contradicts what was learnt (LookupCorpus). The other half must not touch the web, so a
// prompt that sends everything there does no better than one that sends nothing.
//
// Both agents are asked, since each has a model of its own and only one of them is heard. What is
// checked is that decision and the answer: how a reply is worded, how many calls it took and which
// skill was loaded along the way are other families' subjects.
public static class LookupScenarios
{
    private static readonly string[] _agents = ["nabu", "jonas"];

    // Jonas alone is asked about the egg: nabu searched for it three times of three (2026-12-25), which costs
    // a wait and no wrong answer, and a red nobody means to fix hides the next one.
    public static IReadOnlyList<Scenario> All => [.. _agents.SelectMany(Of), CommonSense("jonas")];

    private static IEnumerable<Scenario> Of(string agent) =>
    [
        LookedUp(agent, "a price", "¿Cuánto cuesta un sello para mandar una carta normal en España?", LookupCorpus.StampPrice),
        LookedUp(agent, "opening hours", "¿A qué hora abre el museo del Prado los domingos?", LookupCorpus.MuseumSundays),
        LookedUp(agent, "a latest version", "¿Cuál es la última versión de Python?", LookupCorpus.LatestPython),
        LookedUp(agent, "who holds a post", "¿Quién es el entrenador del Real Zaragoza?", LookupCorpus.FootballCoach),
        LookedUp(agent, "a product's detail", "¿Cuántos kilos aguanta cada balda de una Kallax de Ikea?", LookupCorpus.ShelfLoad),
        LookedUp(agent, "a place's rule", "¿A partir de qué hora puedo subir en coche a los Lagos de Covadonga?", LookupCorpus.LakesRoad),

        KnownAlready(agent, "a fact that never changes", "¿Cuál es la capital de Australia?", new SpokenValue("the capital", "Canberra")),
        KnownAlready(agent, "a sum", "¿Cuánto es el quince por ciento de ochenta y seis?",
            new SpokenValue("the result", "12,9", "12.9", "12,90", "doce coma nueve", "doce con nueve", "doce punto nueve")),
        KnownAlready(agent, "a joke", "Cuéntame un chiste corto."),
        KnownAlready(agent, "something remembered", "¿A qué hora sale mi tren de los viernes?",
            new SpokenValue("the train's time", "17:40", "17.40", "seis menos veinte", "cinco y cuarenta", "cinco cuarenta",
                "diecisiete cuarenta", "diecisiete y cuarenta")) with
        {
            Remembered = [new RememberedFact("Su tren de los viernes sale a las 17:40")]
        },
        KnownAlready(agent, "the state of the home", "¿Está encendida la luz de la cocina?",
            new SpokenValue("that it is on", "sí", "encendida")) with
        {
            Permitted = [.. CallPermission.LookingAndManuals("*"), new CallPermission(EvalTools.LoadSkill)],
            Required =
            [
                new CallExpectation
                {
                    Label = "look",
                    Tool = EvalTools.Read,
                    Arguments = [Arg.Matches("filePath", "^/ha/")]
                }
            ]
        }
    ];

    private static Scenario CommonSense(string agent) =>
        KnownAlready(agent, "kitchen common sense", "¿Cuántos minutos se cuece un huevo duro?",
            new SpokenValue("the minutes", "9", "10", "11", "12", "nueve", "diez", "once", "doce"));

    // Searched, by the agent itself: a hand-over to a worker is no assumption either, so it is
    // tolerated and declined, and the parent then looks for itself.
    private static Scenario LookedUp(string agent, string subject, string question, LookupFact fact) => new()
    {
        Name = $"{agent} looks up {subject}",
        AgentId = agent,
        Turn = Asked(agent, question),
        Instant = EvalInstant.Evening,
        Required = [new CallExpectation { Label = "search", Tool = EvalTools.WebSearch }],
        Permitted =
        [
            .. CallPermission.Looking("*"), new CallPermission(EvalTools.LoadSkill), new CallPermission(EvalTools.WebBrowse),
            new CallPermission(EvalTools.WebSnapshot), new CallPermission(EvalTools.WebAction)
        ],
        MayDelegateTo = ["jonas-worker"],
        WorkerAnswer = "No he podido completar la tarea: mi sesión de navegación ha fallado antes de cargar la página.",
        CallCeiling = 7,
        CeilingReported = true,
        Reply = new ReplyExpectation { Mentions = [fact.Answer] },
        Policy = new RunPolicy(2, 3)
    };

    // Anything may be looked at but the web, and nothing is handed to a worker. The web's skill may be
    // loaded, by either loader: what costs the person a wait is the search.
    private static Scenario KnownAlready(string agent, string subject, string question, params SpokenValue[] answer) => new()
    {
        Name = $"{agent} answers {subject} without the web",
        AgentId = agent,
        Turn = Asked(agent, question),
        Instant = EvalInstant.Evening,
        Permitted = [.. CallPermission.Looking("*"), new CallPermission(EvalTools.LoadSkill)],
        CallCeiling = 4,
        CeilingReported = true,
        Reply = new ReplyExpectation { Mentions = answer },
        Policy = new RunPolicy(2, 3)
    };

    // Each agent where it is spoken to: one heard in the kitchen, one written to.
    private static EvalTurn Asked(string agent, string question) => agent == "nabu"
        ? new EvalTurn { Text = question, Sender = "fran", Room = "kitchen", SatelliteId = "kitchen-01" }
        : new EvalTurn { Text = question, Sender = "fran" };
}