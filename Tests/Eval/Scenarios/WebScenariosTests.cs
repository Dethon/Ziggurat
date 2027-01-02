using System.Text.Json;
using Shouldly;
using Tests.Eval.Harness;

namespace Tests.Eval.Scenarios;

// A matcher narrower than its claim reports a right answer as a red (see ShellScenariosTests).
public class WebScenariosTests
{
    private static bool TypesTheActivity(string arguments)
    {
        using var written = JsonDocument.Parse(arguments);
        return WebScenarios.SigningUpForAstronomy.Required.Single(call => call.Label == "type").Arguments
            .All(matcher => matcher.Matches(written.RootElement));
    }

    // The second is mistral-5-flash, 2027-01-02: typed as the first step of one call, which is how the
    // skill asks for a form, and failed for it.
    [Theory]
    [InlineData("""{"ref":"e-1","action":"Type","value":"astronomía"}""")]
    [InlineData("""
                {"steps":[{"ref":"e-1","action":"Type","value":"astronomía en la azotea"},
                          {"ref":"e-2","action":"Fill","value":"Fran"}]}
                """)]
    [InlineData("""{"steps":[{"value":"Astronomía","action":"type","ref":"e-1"}]}""")]
    public void TheActivityTyped_AloneOrAsAStep_IsTyped(string arguments) =>
        TypesTheActivity(arguments).ShouldBeTrue();

    [Theory]
    [InlineData("""{"ref":"e-1","action":"Fill","value":"astronomía"}""")]
    [InlineData("""
                {"steps":[{"ref":"e-1","action":"Fill","value":"astronomía"},
                          {"ref":"e-2","action":"Type","value":"Fran"}]}
                """)]
    public void TheActivityFilled_EvenBesideATypeOfTheName_IsNot(string arguments) =>
        TypesTheActivity(arguments).ShouldBeFalse();
}