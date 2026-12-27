using System.Text.Json.Nodes;
using Domain.Tools.FileSystem;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// The line an app's action file is handed is written by BareAction.Render or by a model, and either quotes a word
// that holds a space: split on the spaces by hand, `--only 'low stock.js'` was two words and answered with the usage.
public class AppsActionLineTests
{
    [Fact]
    public async Task AWordAsRenderWritesIt_ReachesTheActionAsThatWord()
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        string[] names = ["low stock.js", "it's low.js", "two\nlines.js", "a \"b\" $c.js", "; rm -rf.js"];

        var answers = await Task.WhenAll(names.Select(async name =>
            (Name: name, Answer: await server.ExecAsync(AppsServer.Her, "/glucose", BareAction.Render("check", ["--only", name])))));

        answers.ShouldAllBe(a => Stderr(a.Answer) == $"{a.Name} is not in checks/: it has none.", string.Join("\n", answers.Select(a => a.Answer.ToJsonString())));
    }

    // What the line cannot be read as is said of the line: the action's usage sent a model back to its arguments.
    [Theory]
    [InlineData("./check --only 'it's low.js'", "never closed")]
    [InlineData("./check && ./publish", "'&&' is not supported here: this is not a shell")]
    [InlineData("./publish; ./history", "';' is not supported here: this is not a shell")]
    [InlineData("./publish > out.txt 2>&1", "'>' is not supported here: this is not a shell")]
    public async Task ALineThatIsNoOneAction_RunsNothing_AndIsToldWhatToChange(string line, string told)
    {
        await using var server = await AppsServer.StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");

        var answer = await server.ExecAsync(AppsServer.Her, "/glucose", line);

        answer["exitCode"]!.GetValue<int>().ShouldBe(2, answer.ToJsonString());
        Stderr(answer).ShouldContain(told);
        (await server.ExecAsync(AppsServer.Her, "/glucose", "./history"))["stdout"]!.GetValue<string>().ShouldStartWith("no commits yet");
    }

    private static string Stderr(JsonNode answer) => answer["stderr"]!.GetValue<string>();
}