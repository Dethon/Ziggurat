using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using McpServerApps.Background;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;
using Xunit.Abstractions;

namespace Tests.Integration.AppsRunner;

// A background script that fails is in the app's errors, for the agent to fix: the author's own run with
// its words, at the lines of the file they wrote; another member's as no more than their page's error says.
[Collection(AppsRunnerLanes.Protocol)]
public class AppsBackgroundErrorsTests(AppsRunnerContainer container, ITestOutputHelper output)
    : AppsBackgroundDriver(container, output)
{
    private readonly RecordingMetricsPublisher _metrics = new();

    [Theory]
    [InlineData("await Promise.reject(new TypeError('no such thing'));", "threw", "TypeError: no such thing")]
    // Thrown by a function nobody awaits, once its call is answered: the body waits for the answer, not for a span
    // of time, since a loaded machine answered past the 200 ms it once waited and the body ended with the call open.
    [InlineData("let answered; const got = new Promise((done) => answered = done); async function main() { await apps.state.get(); answered(); throw new TypeError('late'); } setTimeout(() => {}, 300); await null; main(); await got; await new Promise((done) => setTimeout(done, 200));", "threw", "TypeError: late")]
    [InlineData("setTimeout(() => { throw new TypeError('late'); }, 20);", "threw", "TypeError: late")]
    [InlineData("console.log('half '+'\\ud83d'); throw new Error('half \\ud83d');", "threw", "Error: half \uFFFD")]
    [InlineData("const a = ;", "threw", "SyntaxError: Unexpected token ';'")]
    [InlineData("import x from 'y';", "threw", "SyntaxError: Cannot use import statement outside a module")]
    [InlineData("throw 'a string';", "threw", "string: a string")]
    [InlineData("await new Promise((done) => setTimeout(done, 1e6));", "deadline", null)]
    [InlineData("const all = []; while (true) all.push(new Array(1e6).fill(0));", "memory", null)]
    [InlineData("for (let i = 0; i < 2000; i++) console.log('line');", "output", null)]
    [InlineData("Deno.exit(0);", "died", null)]
    [InlineData("Deno.stdout.writeSync(new TextEncoder().encode('not a message\\n')); await new Promise(() => setInterval(() => {}, 1e6));", "protocol", null)]
    [InlineData("await call('cut', {});", "lost", null)]
    public async Task TheAuthorsFailedRun_SaysHowItEnded_OfWhichCommit_AndWhatItThrew(string script, string ended, string? message)
    {
        Runner.FromRunner = said => said.Contains("\"cut\"") ? throw new IOException("cut") : Task.CompletedTask;
        // Three seconds for the run that waits them out, and a minute for the rest: filling the memory gate took a
        // starved machine past three, and the run ended for its time, not its memory.
        var deadline = TimeSpan.FromSeconds(ended == "deadline" ? 3 : 60);
        await using var server = await FailingAsync(script, s => s with { Background = s.Background with { Deadline = deadline } });
        var app = await OnAsync(server, "her-phone");

        await PassAsync(_interval);

        var error = Errors(server, app).ShouldHaveSingleItem();
        error["kind"]!.GetValue<string>().ShouldBe("background");
        error["background"]!.ToJsonString().ShouldBe($$"""{"ended":"{{ended}}","commit":"{{app.PublishedCommit}}"}""");
        error["message"]?.GetValue<string>().ShouldBe(message);
        error["viewer"]!.GetValue<string>().ShouldBe(AppsServer.Her.UserId);
        error["origin"]!.GetValue<string>().ShouldBe("published");
        error["time"]!.GetValue<DateTimeOffset>().ShouldBeInRange(Clock.GetUtcNow() - _interval, Clock.GetUtcNow());
        error["reduced"].ShouldBeNull();
        _metrics.Published.OfType<ErrorEvent>().ShouldHaveSingleItem()
            .Message.ShouldBe($"freezer-{app.Id}: background: {message ?? ended}");
    }

    // Each place is the file's own line and column, whatever ran before it; none of what runs a script is
    // in its stack.
    [Fact]
    public async Task TheAuthorsStack_IsInTheLinesOfTheirOwnFile()
    {
        await using var server = await FailingAsync(
            """
            // Looks, and fails.
            const look = async () => {
              await apps.info('/sugary/README.md');
              throw new RangeError('too far');
            };

            await look();
            """);
        var app = await OnAsync(server, "her-phone");

        await PassAsync(_interval);

        var stack = Errors(server, app).Single()["stack"]!.GetValue<string>();
        stack.ShouldStartWith("RangeError: too far");
        stack.ShouldContain("(background.js:4:9)");
        stack.ShouldContain("(background.js:7:1)");
        new[] { "bootstrap", "file://", "<anonymous>", "eval at" }.Where(stack.Contains).ShouldBeEmpty();
    }

    // The first line is the first, with the last of what the library says before it.
    [Fact]
    public async Task AnErrorOfACallsOwn_IsPlacedWhereItWasMade_OnTheFirstLine()
    {
        await using var server = await FailingAsync("await apps.read('/nowhere/at/all');");
        var app = await OnAsync(server, "her-phone");

        await PassAsync(_interval);

        var error = Errors(server, app).Single();
        error["message"]!.GetValue<string>().ShouldStartWith("ReadError: ");
        error["stack"]!.GetValue<string>().ShouldContain("background.js:1:1");
        error["stack"]!.GetValue<string>().ShouldNotContain("<anonymous>");
    }

    [Fact]
    public async Task WhatIsKeptOfTheAuthors_IsBounded()
    {
        await using var server = await FailingAsync(
            "const error = new Error('m'.repeat(5000));\nerror.stack = 's'.repeat(50000);\nthrow error;");
        var app = await OnAsync(server, "her-phone");

        await PassAsync(_interval);

        var error = Errors(server, app).Single();
        error["message"]!.GetValue<string>().Length.ShouldBe(1000);
        error["stack"]!.GetValue<string>().Length.ShouldBe(8000);
        _metrics.Published.OfType<ErrorEvent>().Single().Message.Length.ShouldBeLessThan(1100);
    }

    // A stack is the script's to write, up to what the launcher passes on, and every run waits on this one:
    // reading the worst there is takes no time anybody would notice.
    [Fact]
    public async Task AStackMadeToBeSlowToRead_HoldsNobodyUp()
    {
        await using var server = await FailingAsync(
            "const error = new Error('slow');\nerror.stack = 'eval at , '.repeat(90_000);\nthrow error;");
        var app = await OnAsync(server, "her-phone");

        await PassAsync(_interval).WaitAsync(TimeSpan.FromSeconds(20));

        Errors(server, app).Single()["message"]!.GetValue<string>().ShouldBe("Error: slow");
    }

    // Another member's run may hold what only they may read, in any word a script can write: each has a
    // canary here, and nothing of any of them is kept or told to the operator. What is left is how it ended,
    // a standard name, and places that are in the script the server itself served.
    [Fact]
    public async Task AnotherMembersFailedRun_IsReduced_AndNothingItsScriptSaidIsKeptAnywhere()
    {
        const string script =
            """
            const { rows } = await apps.query('/sugary', 'select notes from meals');
            const canary = rows[0][0];
            console.error(canary);
            await apps.state.set(canary);
            await apps.notify({ title: canary, body: canary });
            const error = new TypeError(canary);
            error.stack = [
              canary, `    at ${canary} (eval at <anonymous> (file:///runner/${canary}.mjs:1:1), <anonymous>:5:7)`,
              `    at ${canary}.js:4:1`, `    at <anonymous>:4:1`, '    at <anonymous>:3:1', '    at <anonymous>:2:1',
              '    at <anonymous>:999:1', '    at <anonymous>:5:999', '    at <anonymous>:0:0', '    at <anonymous>:99999999999:1',
              ...Array(40).fill('    at <anonymous>:6:1')
            ].join('\n');
            throw error;
            """;
        await using var server = await FailingAsync(script);
        var app = await OnAsync(server, "his-phone", AppsServer.Him);

        await PassAsync(_interval);

        var error = Errors(server, app).ShouldHaveSingleItem();
        error.AsObject().Select(field => field.Key).ShouldBe(
            ["time", "kind", "name", "frames", "viewer", "origin", "background", "reduced"], ignoreOrder: true);
        error["name"]!.GetValue<string>().ShouldBe("TypeError");
        error["background"]!["ended"]!.GetValue<string>().ShouldBe("threw");
        error["viewer"]!.GetValue<string>().ShouldBe(AppsServer.Him.UserId);
        error["frames"]!.AsArray().Select(frame => frame!.GetValue<string>()).ShouldBe(
            ["background.js:2:7", "background.js:1:1", .. Enumerable.Repeat("background.js:3:1", 8)]);
        Push.Sent.ShouldNotBeEmpty("the canary was read, and told to him alone");
        (await File.ReadAllTextAsync(server.Store.ErrorsFile(app))).ShouldNotContain("paella");
        var told = _metrics.Published.OfType<ErrorEvent>().ShouldHaveSingleItem();
        told.Message.ShouldBe($"freezer-{app.Id}: background: TypeError");
        told.TenantId.ShouldBe(AppsServer.Her.TenantId);
    }

    [Theory]
    [InlineData("const error = new Error('x'); error.name = 'his paella'; throw error;", "Error")]
    [InlineData("throw 'his paella';", "Error")]
    [InlineData("throw new RangeError('his paella');", "RangeError")]
    [InlineData("console.log('his paella'); Deno.exit(0);", null)]
    public async Task AnotherMembersErrorsName_IsAStandardOne_OrError_AndNoneWhereNothingWasThrown(string script, string? name)
    {
        await using var server = await FailingAsync(script);
        var app = await OnAsync(server, "his-phone", AppsServer.Him);

        await PassAsync(_interval);

        Errors(server, app).Single()["name"]?.GetValue<string>().ShouldBe(name);
        (await File.ReadAllTextAsync(server.Store.ErrorsFile(app))).ShouldNotContain("paella");
    }

    // A script failing at every run says so once a day for each commit and person, its words and columns
    // aside, so the rest of what went wrong stays in the file; another failure, another commit's or another
    // person's is its own.
    [Fact]
    public async Task TheSameFailure_IsKeptOnceADay_AndAnyOtherAtOnce()
    {
        const string script =
            """
            const count = Number((await apps.query('/sugary', 'select count(*) from meals')).rows[0][0]);
            if (count === 1) throw new Error(`at ${Date.now()}`);
            throw new Error(`at ${Date.now()}`);
            """;
        await using var server = await FailingAsync(script);
        var app = await OnAsync(server, "her-phone");
        await PassAsync(_interval * 3);
        Errors(server, app).Count.ShouldBe(1);

        await SaveMealAsync(AppsServer.Her, "another");
        await PassAsync(_interval * 2);
        Errors(server, app).Select(Frame).ShouldBe(["(background.js:3:7)", "(background.js:2:24)"]);

        await OnAsync(server, "his-phone", AppsServer.Him);
        await PassAsync(_interval * 2);
        Errors(server, app).Select(error => error["viewer"]!.GetValue<string>()).ShouldBe(
            [AppsServer.Him.UserId, AppsServer.Her.UserId, AppsServer.Her.UserId]);

        await WriteAsync(server, script + "\n");
        await ShouldRunAsync(server, "./publish");
        await PassAsync(_interval * 2);
        Errors(server, app).Count.ShouldBe(5);

        await Clock.AdvancePastLiveAsync(_poll, TimeSpan.FromDays(1));
        await PassAsync(_interval);
        Errors(server, app).Count.ShouldBe(7);
    }

    // A run that never was, for whatever reason, is no failure; nor is one that ended as it should.
    [Fact]
    public async Task ASkippedRun_OrAWholeOne_IsNoError()
    {
        await using var server = await FailingAsync("throw new Error('not yet');");
        var app = await OnAsync(server, "her-phone");
        server.Feature.On = false;
        await PassAsync(_interval);
        server.Feature.On = true;
        Runner.Down = true;
        await PassAsync(_interval);
        await using (var other = await ScriptRun.StartAsync(Container.Address, "await call('until', {});", TimeSpan.FromSeconds(30)))
        {
            Runner.Down = false;
            await PassAsync(_interval);
            Runner.Runs.ShouldBeGreaterThan(0);
            await other.EndAsync();
        }

        Errors(server, app).ShouldBeEmpty();
        await WriteAsync(server, "await apps.notify({ title: 'Whole', body: 'ended' });");
        await ShouldRunAsync(server, "./publish");
        await PassAsync(_interval);

        Told().ShouldNotBeEmpty();
        Errors(server, app).ShouldBeEmpty();
        _metrics.Published.OfType<ErrorEvent>().ShouldBeEmpty();
    }

    // An app deleted while its script runs is not made again by what went wrong in it.
    [Fact]
    public async Task ADeletedAppsFailedRun_IsDropped()
    {
        await using var server = await FailingAsync("await call('meanwhile', {}).catch(() => {});\nthrow new Error('after it went');");
        var app = await OnAsync(server, "her-phone");
        var deleted = false;
        Runner.FromRunner = async said =>
        {
            if (said.Contains("\"meanwhile\"") && !deleted)
            {
                await server.Store.DeleteAsync(app);
                deleted = true;
            }
        };

        await PassAsync(_interval);

        deleted.ShouldBeTrue();
        Directory.Exists(Path.GetDirectoryName(server.Store.ErrorsFile(app))).ShouldBeFalse();
    }

    private static string Frame(JsonNode error)
    {
        var stack = error["stack"]!.GetValue<string>();
        var at = stack.IndexOf("(background.js", StringComparison.Ordinal);
        return stack[at..(stack.IndexOf(')', at) + 1)];
    }

    private static IReadOnlyList<JsonNode> Errors(AppsServer server, BuiltApp app) =>
        File.Exists(server.Store.ErrorsFile(app))
            ? [.. File.ReadAllLines(server.Store.ErrorsFile(app)).Select(line => JsonNode.Parse(line)!)]
            : [];

    private async Task<BuiltApp> OnAsync(AppsServer server, string device, Account? person = null)
    {
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(person ?? AppsServer.Her, host), device);
        return (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single();
    }

    private Task<AppsServer> FailingAsync(string script, Func<AppsSettings, AppsSettings>? configure = null) =>
        RunningAsync(script, configure, services: services => services.AddSingleton<IMetricsPublisher>(_metrics));
}