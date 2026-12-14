using System.Text.RegularExpressions;
using Shouldly;
using Tests.Eval.Harness;

namespace Tests.Unit.WebChat.Client;

// The app calls the page's globals from its first render. Its runtime, from a warm cache, is up before a
// script listed after it has arrived over a slow connection, and the first render then failed for good
// ("Could not find 'markHelper.get'", met by a page opened again while the suite ran).
public sealed partial class PageScriptOrderTests
{
    [Fact]
    public void TheRuntime_IsStartedAfterEveryScriptItsAppCalls()
    {
        var page = File.ReadAllText(Path.Combine(RepositoryRoot.Path, "WebChat.Client", "wwwroot", "index.html"));

        var scripts = Sources().Matches(page).Select(m => m.Groups[1].Value).ToList();

        scripts.ShouldContain("js/space.js");
        scripts[^1].ShouldBe("_framework/blazor.webassembly.js");
    }

    [GeneratedRegex("<script[^>]*\\ssrc=\"([^\"]+)\"")]
    private static partial Regex Sources();
}