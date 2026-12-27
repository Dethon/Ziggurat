using McpServerSugary.Refusals;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Unit.McpServerSugary;

public class RefusalCodeTests
{
    // The app's test words every code of the file (errors.test.ts), so a code the server can answer and the file
    // does not name would reach a person as a plain "not saved".
    [Fact]
    public void EveryCodeTheServerCanAnswer_IsInTheFileTheAppWordsThemFrom() =>
        Enum.GetValues<RefusalCode>().Select(code => code.Word())
            .ShouldBe(SugaryRefusals.Cases().Select(refusal => refusal.Key), ignoreOrder: true);
}