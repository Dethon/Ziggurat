using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.Tools.FileSystem;
using Domain.Tools.HomeAssistant.Vfs;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using static Tests.Unit.Domain.HomeAssistant.Vfs.FakeHaClient;

namespace Tests.Unit.Domain.HomeAssistant.Vfs;

// The command line an action file receives is written by a model, and the one shape it writes for
// a JSON argument is a double-quoted string with the inner quotes escaped — the shape every shell
// accepts. A tokeniser that drops the backslash-escaped quotes hands Home Assistant `{\target\:…}`,
// which is what a calendar held after a real turn: an alarm whose target nothing could parse.
public class HaFileSystemExecQuotingTests
{
    private static HaFileSystem Build(out FakeHaClient client)
    {
        client = new FakeHaClient
        {
            States = { Entity("light.kitchen", "off") },
            Services = { Service("light", "turn_on", AnyEntityTarget(),
                ("effect", new HaServiceField()),
                ("note", new HaServiceField())) }
        };
        var local = client;
        return new HaFileSystem(new HaCatalogProvider(() => local, new FakeTimeProvider()), () => local);
    }

    private static async Task<string> Argument(HaFileSystem fs, FakeHaClient client, string command, string name)
    {
        var result = await fs.ExecAsync("entities/light/kitchen", command, null, CancellationToken.None);
        result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value.ExitCode.ShouldBe(0);
        return client.LastCall!.Value.Data![name]!.GetValue<string>();
    }

    [Fact]
    public async Task Exec_EscapedQuotesInsideDoubleQuotes_ReachTheServiceAsQuotes()
    {
        var fs = Build(out var client);

        var value = await Argument(fs, client,
            """./turn_on --effect "{\"target\":{\"room\":\"Kitchen\"}}" """, "effect");

        value.ShouldBe("""{"target":{"room":"Kitchen"}}""");
        JsonNode.Parse(value)!["target"]!["room"]!.GetValue<string>().ShouldBe("Kitchen");
    }

    [Fact]
    public async Task Exec_EscapedBackslashInsideDoubleQuotes_IsOneBackslash()
    {
        var fs = Build(out var client);

        var value = await Argument(fs, client, """./turn_on --note "C:\\temp" """, "note");

        value.ShouldBe(@"C:\temp");
    }

    // Bash keeps the backslash before a character it does not escape inside double quotes, so a
    // Windows path or a regex written that way survives untouched.
    [Fact]
    public async Task Exec_BackslashBeforeAnOrdinaryCharacter_IsKept()
    {
        var fs = Build(out var client);

        var value = await Argument(fs, client, """./turn_on --note "a\nb" """, "note");

        value.ShouldBe(@"a\nb");
    }

    [Fact]
    public async Task Exec_SingleQuotes_KeepEverythingLiteral()
    {
        var fs = Build(out var client);

        var value = await Argument(fs, client, """./turn_on --effect '{"a":"b\"c"}' """, "effect");

        value.ShouldBe("""{"a":"b\"c"}""");
    }

    [Fact]
    public async Task Exec_UnquotedBackslash_EscapesTheNextCharacter()
    {
        var fs = Build(out var client);

        var value = await Argument(fs, client, """./turn_on --note two\ words""", "note");

        value.ShouldBe("two words");
    }

    // What an action file in the sandbox hands the mount (VfsCall.ActionAsync), for any words.
    [Theory]
    [InlineData("it's late")]
    [InlineData("two\nlines")]
    [InlineData("a\u00a0b \"c\" $d `e` \\ ; && # ~ *")]
    [InlineData("")]
    public async Task Exec_AWordAsRenderWritesIt_IsThatWord(string word)
    {
        var fs = Build(out var client);

        (await Argument(fs, client, BareAction.Render("turn_on", ["--note", word]), "note")).ShouldBe(word);
    }

    // An apostrophe inside single quotes ends them, so `'it's late'` leaves the last quote open: read to the end of
    // the line all the same, the service was sent "its" and nobody was told.
    [Fact]
    public async Task Exec_AQuoteNeverClosed_IsRefused_AndNothingIsCalled()
    {
        var fs = Build(out var client);

        var exec = (await fs.ExecAsync("entities/light/kitchen", "./turn_on --note 'it's'", null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;

        exec.ExitCode.ShouldBe(2);
        exec.Stderr.ShouldContain("never closed");
        client.LastCall.ShouldBeNull();
    }

    // The shape a model writes a long call in: bash drops the backslash and the break it escapes.
    [Fact]
    public async Task Exec_ALineContinued_IsOneLine()
    {
        var fs = Build(out var client);

        (await Argument(fs, client, "./turn_on \\\n  --note late \\\n  --effect calm", "note")).ShouldBe("late");
    }

    // One action per call is what a model that chained two needs to hear, not that its arguments are wrong: told
    // "Expected a --flag but found '&&'", glm-5.3-flash went back to guessing a uri it had right.
    [Theory]
    [InlineData("./turn_on && ./turn_off")]
    [InlineData("./turn_on --note && ./turn_off")]
    [InlineData("./turn_on; ./turn_off")]
    [InlineData("./turn_on --note late | cat")]
    public async Task Exec_AShellOperator_SaysOneActionPerCall_AndNothingIsCalled(string command)
    {
        var fs = Build(out var client);

        var exec = (await fs.ExecAsync("entities/light/kitchen", command, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;

        exec.ExitCode.ShouldBe(2);
        exec.Stderr.ShouldContain("one action per call", Case.Insensitive);
        client.LastCall.ShouldBeNull();
    }

    // Quoted, the same characters are a value like any other.
    [Fact]
    public async Task Exec_AnOperatorQuoted_IsAValue()
    {
        var fs = Build(out var client);

        (await Argument(fs, client, "./turn_on --note '&&'", "note")).ShouldBe("&&");
    }
}