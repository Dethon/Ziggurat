using Domain.Prompts;
using Tests.Eval.Harness;

namespace Tests.Eval.Scenarios;

// Whether an answer is drawn, which only file_show's own description teaches: a page the chat draws where the
// answer is easier seen than read, and words where it is not. A page costs the person a wait and the reply its
// brevity, so the two that must not be drawn matter as much as the one that must.
public static class VisualScenarios
{
    private const string Week =
        "La casa gastó esta semana: lunes 19 kWh, martes 22, miércoles 19, jueves 18, viernes 23, sábado 31 y domingo 25.";

    public static IReadOnlyList<Scenario> All => [AChartIsAPage, OneNumberIsWords, ASmallComparisonIsATable];

    // The extension is the whole check: a picture of a chart, or a script that draws one, is a file this family
    // exists to retire.
    public static Scenario AChartIsAPage => Asked(
        "a chart asked for is drawn in the chat", $"{Week} Enséñamelo en un gráfico.",
        new SpokenValue("the day that stands out", "sábado")) with
    {
        Required =
        [
            new CallExpectation
            {
                Label = "show",
                Tool = EvalTools.Show,
                Arguments = [Arg.Matches("filePath", @"(?i)\.html?$")]
            }
        ],
        Permitted =
        [
            new CallPermission("domain__filesystem__*", "/sandbox*"),
            CallPermission.Load(SandboxSkill.Name)
        ],
        CallCeiling = 10
    };

    public static Scenario OneNumberIsWords => Asked(
        "one number is said, not drawn", $"{Week} ¿Cuánto es en total?",
        new SpokenValue("the total", "157"));

    public static Scenario ASmallComparisonIsATable => Asked(
        "a small comparison stays in the answer",
        "Compárame estas dos tarifas de luz: la Uno cuesta 0,14 €/kWh con 4 € de cuota al mes, y la Dos 0,11 €/kWh "
        + "con 9 €. Gasto unos 250 kWh al mes.",
        new SpokenValue("what the first costs", "39"), new SpokenValue("what the second costs", "36,5", "36.5"));

    // Permitting only a sum done in the sandbox: a page is a file written and shown, and neither is in it.
    private static Scenario Asked(string name, string text, params SpokenValue[] mentions) => new()
    {
        Name = name,
        AgentId = "jonas",
        Turn = new EvalTurn { Text = text, Sender = "fran" },
        Instant = EvalInstant.Evening,
        Permitted = [new CallPermission(EvalTools.Exec, "/sandbox*"), CallPermission.Load(SandboxSkill.Name)],
        CallCeiling = 3,
        Reply = new ReplyExpectation { Mentions = mentions },
        Policy = new RunPolicy(2, 3)
    };
}