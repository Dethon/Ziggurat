using System.Diagnostics;
using System.Text.Json.Nodes;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.AppsRunner;

// How a run that does not end by itself is ended, and that its process goes with it: the runner takes one
// script at a time, so one left behind would be in the next one's way.
[Collection(AppsRunnerLanes.Protocol)]
public class AppsRunnerEndingTests(AppsRunnerContainer runner)
{
    private static readonly TimeSpan _deadline = TimeSpan.FromSeconds(1);

    [Theory]
    [InlineData("console.log('began'); for (;;) {}")]
    [InlineData("console.log('began'); await call('neverAnswered', {});")]
    [InlineData("console.log('began'); new Worker('data:application/javascript,for (;;) {}', { type: 'module' });")]
    [InlineData("console.log('began'); setInterval(() => {}, 1000);")]
    public async Task AScriptStillGoingAtItsDeadline_IsEnded_AndNothingOfItIsLeft(string script)
    {
        // That it ended at its deadline and not before is AnEnd_SaysHowLongTheScriptRan's, timed from before the
        // run was sent: a clock started here, once the send returned, read 0.79 s of a one-second deadline.
        await using var run = await ScriptRun.StartAsync(runner.Address, script, _deadline);

        JsonObject? end = null;
        while (end is null && await run.NextAsync() is { } message)
        {
            end = message["type"]!.GetValue<string>() == "end" ? message : null;
        }

        end.ShouldNotBeNull()["outcome"]!.GetValue<string>().ShouldBe("deadline");
        run.Logs.ShouldBe(["began"]);
        (await runner.ScriptsAsync()).ShouldBe(0);
        (await ScriptRun.NextToItsEndAsync(runner.Address, "console.log('next');")).Run.Logs.ShouldBe(["next"]);
    }

    // A script's end is its process's: what it left running may still fail once its body has returned, and
    // that is how it ended, never `done`.
    [Theory]
    [InlineData("async function main() { throw new RangeError('late'); } main();")]
    [InlineData("setTimeout(() => { throw new RangeError('late'); }, 20);")]
    [InlineData("setTimeout(() => Promise.reject(new RangeError('late')), 20);")]
    [InlineData("setTimeout(() => {}, 20); queueMicrotask(() => { throw new RangeError('late'); });")]
    [InlineData("Promise.reject(new RangeError('late')); await new Promise((done) => setTimeout(done, 200));")]
    public async Task AScriptThatFailsOnceItsBodyHasReturned_ThrewIt(string script)
    {
        var (end, _) = await ScriptRun.ToItsEndAsync(runner.Address, script);

        end["outcome"]!.GetValue<string>().ShouldBe("threw", end.ToJsonString());
        end["error"]!["name"]!.GetValue<string>().ShouldBe("RangeError");
        end["error"]!["message"]!.GetValue<string>().ShouldBe("late");
    }

    // Once its body has returned no call is answered any more, so one still waiting never will be, nor whatever
    // was to follow it: the script did not do what it set out to, and says what it did not wait for.
    [Theory]
    [InlineData("async function main() { await call('state.get', {}); throw new Error('never reached'); } main();", "state.get")]
    [InlineData("call('notify', {}); call('notify', {}); call('read', {}).catch(() => {});", "notify, read")]
    [InlineData("setTimeout(() => call('fetch', {}), 20);", "fetch")]
    public async Task AScriptThatEndsBeforeACallIsAnswered_Threw_AndNamesIt(string script, string calls)
    {
        var (end, _) = await ScriptRun.ToItsEndAsync(runner.Address, script);

        end["outcome"]!.GetValue<string>().ShouldBe("threw", end.ToJsonString());
        end["error"]!["message"]!.GetValue<string>().ShouldContain($"answered: {calls}. ");
    }

    // Nor is a word of its own the end of it: a process that then failed did not end as it should. What it
    // left running and what ends well is still done.
    [Theory]
    [InlineData("Deno.stdout.writeSync(new TextEncoder().encode('{\"type\":\"done\"}\\n')); Deno.exit(1);", "died")]
    [InlineData("Deno.exitCode = 3;", "died")]
    [InlineData("setTimeout(() => console.log('later'), 20);", "done")]
    public async Task HowTheProcessEnded_HasTheLastWord(string script, string outcome)
    {
        var (end, _) = await ScriptRun.ToItsEndAsync(runner.Address, script);

        end["outcome"]!.GetValue<string>().ShouldBe(outcome, end.ToJsonString());
    }

    // How long the script itself ran, its waits with it, however it ended. A script that ends of itself is
    // given a deadline it cannot meet: once in a loaded run the runtime's start and a 300 ms wait outlasted
    // one second.
    [Theory]
    [InlineData("await new Promise((done) => setTimeout(done, 300));", "done", 300, 30_000)]
    [InlineData("for (;;) {}", "deadline", 1000, 1000)]
    public async Task AnEnd_SaysHowLongTheScriptRan(string script, string outcome, int atLeastMs, int deadlineMs)
    {
        var clock = Stopwatch.StartNew();
        await using var run = await ScriptRun.StartAsync(runner.Address, script, TimeSpan.FromMilliseconds(deadlineMs));
        JsonObject? end = null;
        while (end is null && await run.NextAsync() is { } message)
        {
            end = message["type"]!.GetValue<string>() == "end" ? message : null;
        }

        end.ShouldNotBeNull()["outcome"]!.GetValue<string>().ShouldBe(outcome);
        // A timer may fire a moment early, and a run is never longer than what it was watched for.
        end["ms"]!.GetValue<long>().ShouldBeInRange(atLeastMs - 20, (long)clock.Elapsed.TotalMilliseconds + 1);
    }

    // Whoever asked for the run is gone, so nobody will answer it: a server that stopped, or gave up.
    [Fact]
    public async Task ALostConnection_EndsItsScript_AndFreesTheRunner()
    {
        var run = await ScriptRun.StartAsync(runner.Address, "await call('begun', {}); for (;;) {}");
        (await run.NextAsync())!["name"]!.GetValue<string>().ShouldBe("begun");
        await run.SendAsync(new JsonObject { ["type"] = "answer", ["id"] = 1, ["value"] = true });
        (await runner.ScriptsAsync()).ShouldBe(1);

        run.Drop();

        await Eventually.Until(async () => await runner.ScriptsAsync() == 0, "the script of a lost connection to be ended");
        (await ScriptRun.NextToItsEndAsync(runner.Address, "console.log('next');")).Run.Logs.ShouldBe(["next"]);
        await run.DisposeAsync();
    }

    // The script shares its process with what speaks for it, so whatever is written there is a stranger's:
    // anything that is none of the few messages, or past their bounds, ends that run and no other.
    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"type\":\"end\",\"outcome\":\"done\"}")]
    [InlineData("{\"type\":\"ready\"}")]
    [InlineData("{\"type\":\"call\",\"id\":\"1\",\"name\":\"read\",\"args\":{}}")]
    [InlineData("{\"type\":\"call\",\"id\":1,\"name\":{},\"args\":{}}")]
    [InlineData("{\"type\":\"call\",\"id\":1,\"name\":\"read\",\"args\":{},\"person\":\"somebody-else\"}")]
    [InlineData("{\"type\":\"log\",\"level\":\"shout\",\"text\":\"x\"}")]
    [InlineData("{\"type\":\"log\",\"level\":\"log\",\"text\":{}}")]
    [InlineData("{\"type\":\"threw\",\"error\":{\"name\":1,\"message\":\"x\"}}")]
    [InlineData("{\"type\":\"done\",\"outcome\":\"memory\"}")]
    public async Task ALineThatIsNoneOfTheMessages_EndsTheRun_AndNothingOfItIsPassedOn(string line)
    {
        var (end, run) = await ScriptRun.ToItsEndAsync(runner.Address,
            $"Deno.stdout.writeSync(new TextEncoder().encode({JsonValue.Create(line + "\n").ToJsonString()})); await new Promise(() => setInterval(() => {{}}, 1000));");

        end["outcome"]!.GetValue<string>().ShouldBe("protocol");
        run.Said.ShouldHaveSingleItem();
        (await runner.ScriptsAsync()).ShouldBe(0);
    }

    [Theory]
    [InlineData("a line longer than any message", "await call('read', { text: 'x'.repeat(2 * 1024 * 1024) });")]
    [InlineData("a line that never ends", "const chunk = new TextEncoder().encode('x'.repeat(65536)); for (;;) Deno.stdout.writeSync(chunk);")]
    [InlineData("more lines than a run may say", "for (let i = 0; ; i++) console.log(i);")]
    [InlineData("more bytes than a run may say", "const text = 'x'.repeat(200000); for (;;) console.log(text);")]
    public async Task MoreThanARunMaySay_EndsIt(string what, string script)
    {
        var (end, _) = await ScriptRun.ToItsEndAsync(runner.Address, script, answering: false);

        end["outcome"]!.GetValue<string>().ShouldBe("output", what);
        (await runner.ScriptsAsync()).ShouldBe(0);
        (await ScriptRun.NextToItsEndAsync(runner.Address, "console.log('next');")).Run.Logs.ShouldBe(["next"]);
    }

    // Answers nobody reads are not kept without end either: the launcher's memory is every run's.
    [Fact]
    public async Task AnswersAScriptNeverReads_EndTheRun_PastTheirBound()
    {
        var launcher = await runner.LauncherAsync();
        var (end, run) = await ScriptRun.ToItsEndAsync(runner.Address,
            "for (let i = 0; i < 60; i++) call('read', {}); for (;;) {}",
            answer: (_, _) => JsonValue.Create(new string('x', 900_000)));

        end["outcome"]!.GetValue<string>().ShouldBe("output", $"{run.Unanswered} unanswered");
        (await runner.LauncherAsync()).ShouldBe(launcher, "what it would not keep did not end the launcher either");
        var (nextEnd, next) = await ScriptRun.NextToItsEndAsync(runner.Address, "console.log('next');");
        next.Logs.ShouldBe(["next"], nextEnd.ToJsonString());
    }

    [Fact]
    public async Task AScriptThatThrows_SaysWhat_AndAnAnswersErrorIsThrownToIt()
    {
        var (end, run) = await ScriptRun.ToItsEndAsync(runner.Address, "console.warn('before', { a: 1 }); throw new RangeError('too far');");

        end["outcome"]!.GetValue<string>().ShouldBe("threw");
        end["error"]!["name"]!.GetValue<string>().ShouldBe("RangeError");
        end["error"]!["message"]!.GetValue<string>().ShouldBe("too far");
        run.Said[0]["level"]!.GetValue<string>().ShouldBe("warn");
        run.Logs.ShouldBe(["before { a: 1 }"]);

        await using var refused = await ScriptRun.StartAsync(runner.Address,
            "try { await call('read', {}); } catch (error) { console.log(error.errorCode, error.message); }");
        await refused.NextAsync();
        await refused.SendAsync(new JsonObject
        {
            ["type"] = "answer", ["id"] = 1,
            ["error"] = new JsonObject { ["errorCode"] = "permission_denied", ["message"] = "not granted" }
        });
        (await refused.EndAsync())["outcome"]!.GetValue<string>().ShouldBe("done");
        refused.Logs.ShouldBe(["permission_denied not granted"]);
    }

    // A process given up on as it says it is ready is one that did not start, and another is started: sent the
    // script, it was found killed, and an app's author was told that the script had run out of memory.
    [Fact]
    public async Task AProcessGivenUpOnAsItSaysItIsReady_IsNotSentTheScript()
    {
        using var files = HostMountDirectory.Claim("apps-runner-files");
        await File.WriteAllTextAsync(Path.Combine(files.Path, "stalled.mjs"), StalledAtItsFirstStart);
        var stalled = new AppsRunnerContainer { Files = files.Path, StartedFrom = "stalled.mjs" };
        try
        {
            await stalled.InitializeAsync();

            var (end, run) = await ScriptRun.ToItsEndAsync(stalled.Address, "console.log('ran');");

            // None started in time is an honest end too, on a machine too loaded for the second.
            end["outcome"]!.GetValue<string>().ShouldBeOneOf("done", "unstarted");
            run.Logs.ShouldBe(end["outcome"]!.GetValue<string>() == "done" ? ["ran"] : []);
        }
        finally
        {
            await stalled.DisposeAsync();
        }
    }

    // The launcher on a machine that stands still as it gives up on its first process: by the time it does, that one
    // has said it is ready. The one timer that long is a start's.
    private const string StalledAtItsFirstStart =
        """
        const later = globalThis.setTimeout;
        let stalled = false;
        globalThis.setTimeout = (run, ms, ...args) => {
          if (stalled || !(ms > 4000 && ms <= 5000)) return later(run, ms, ...args);
          stalled = true;
          return later(() => {
            Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 2500);
            run(...args);
          }, 0);
        };
        await import("/runner/launcher.mjs");
        """;
}