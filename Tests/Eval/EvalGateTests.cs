using Shouldly;

namespace Tests.Eval;

// A pass narrowed to the scenarios whose names carry a phrase, for comparing models on one
// question without paying for the rest of its family. Unset, a pass runs what its filter selects.
public class EvalGateTests
{
    [Fact]
    public void Selects_NothingAsked_RunsEveryScenario()
    {
        EvalGate.Selects("a unit is spelled out rather than read as a symbol", only: null).ShouldBeTrue();
        EvalGate.Selects("a unit is spelled out rather than read as a symbol", only: " ").ShouldBeTrue();
    }

    [Fact]
    public void Selects_APhrase_RunsOnlyTheScenariosWhoseNameCarriesIt_InAnyCase()
    {
        EvalGate.Selects("the air conditioners that are on are counted across rooms", only: "Air Conditioners ")
            .ShouldBeTrue();
        EvalGate.Selects("a unit is spelled out rather than read as a symbol", only: "air conditioners")
            .ShouldBeFalse();
    }
}