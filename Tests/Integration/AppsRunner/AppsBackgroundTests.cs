using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Domain.Apps;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.Sugary;
using McpServerApps.Background;
using McpServerApps.Settings;
using McpServerSugary.Store;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.Integration.Fixtures;
using Xunit.Abstractions;

namespace Tests.Integration.AppsRunner;

// A built app's background script: with every page closed it runs on its interval in the real runner, as
// each person who turned the app's notifications on, reads the household as them and tells them alone.
// Against the agent's real route over Sugary, whose log is each person's own, so who a script reads as
// shows. The clock is the test's, shared by the apps server and the agent; a relay in front of the runner
// keeps what is sent to it.
[Collection(AppsRunnerLanes.Scripts)]
public class AppsBackgroundTests(AppsRunnerContainer container, ITestOutputHelper output)
    : AppsBackgroundDriver(container, output)
{
    [Fact]
    public async Task WithEveryPageClosed_AScriptTellsEachPersonWhatItReadAsThem_AndRunsForNobodyElse()
    {
        await using var server = await RunningAsync(TellsNotes);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        await PassAsync(_interval);
        Runner.Runs.ShouldBe(1, "he never turned them on");
        Told().ShouldBe([("her-phone", "her lentils")]);

        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Him, host), "his-phone");
        await PassAsync(_interval);

        Runner.Runs.ShouldBe(3);
        Told().Skip(1).ShouldBe([("her-phone", "her lentils"), ("his-phone", "his paella")], ignoreOrder: true);
    }

    // What runs is what is served: the tree, the preview among it, changes nothing until a publish, which
    // needs nobody to agree again, and a rollback brings back the script it served.
    [Fact]
    public async Task TheServedCommitsScriptRuns_AndAPublishOrARollbackChangesTheNext()
    {
        await using var server = await RunningAsync("await apps.notify({ title: 'Which', body: 'first' });");
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        await PassAsync(_interval);

        await WriteAsync(server, "await apps.notify({ title: 'Which', body: 'second' });");
        await PassAsync(_interval);
        await ShouldRunAsync(server, "./publish");
        await PassAsync(_interval);
        await ShouldRunAsync(server, "./rollback HEAD~1");
        await PassAsync(_interval);

        Told().Select(told => told.Body).ShouldBe(["first", "first", "second", "first"]);
    }

    // A script published later runs for whoever had notifications on before there was one.
    [Fact]
    public async Task AScriptPublishedLater_RunsForWhoeverHadThemOn()
    {
        await using var server = await RunningAsync(script: null);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        await PassAsync(_interval);
        Runner.Runs.ShouldBe(0);

        await WriteAsync(server, TellsNotes, withManifest: true);
        await PassAsync(_interval);
        Runner.Runs.ShouldBe(0);
        await ShouldRunAsync(server, "./publish");
        await PassAsync(_interval);

        Told().ShouldBe([("her-phone", "her lentils")]);
    }

    // Shared, the script reads no more than an owner approved, its author's run too, and once approved it does.
    [Fact]
    public async Task ASharedAppsScript_ReadsOnlyWithinTheApprovedReach()
    {
        await using var server = await RunningAsync(
            """
            try {
              await apps.query('/sugary', 'select notes from meals');
              await apps.notify({ title: 'Read', body: 'went through' });
            } catch (error) {
              await apps.notify({ title: 'Refused', body: [error instanceof apps.ReadError, error.name, error.operation, error.path,
                error.errorCode, error.retryable, error.message.length > 0, error.hint?.length > 0].join(' ') });
            }
            """);
        var host = Share(server, AppReach.None);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Him, host), "his-phone");

        await PassAsync(_interval);
        Told().Select(told => told.Body).ShouldBe(Enumerable.Repeat("true ReadError query /sugary permission_denied false true true", 2));
        Share(server);
        await PassAsync(_interval);

        Told().Skip(2).Select(told => told.Body).ShouldBe(["went through", "went through"]);
    }

    // Any session a device of theirs is on will do while it stands, and one that ended takes its own device with
    // it. With none left nothing runs, and a session alone brings nothing back: WebChat's notifications on
    // somewhere again do, with nothing turned on anew in the app.
    [Fact]
    public async Task ARun_StandsOnAnyDevicesSessionThatStillDoes_AndWaitsWhileThereIsNone()
    {
        await using var server = await RunningAsync(TellsNotes);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host, "session-phone"), "her-phone");
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host, "session-laptop"), "her-laptop");
        SignIns.End("session-phone");

        await PassAsync(_interval);
        Told().ShouldBe([("her-laptop", "her lentils")]);

        SignIns.End("session-laptop");
        await PassAsync(_interval);
        SignIns.Restore("session-phone");
        SignIns.Restore("session-laptop");
        await PassAsync(_interval);

        Runner.Runs.ShouldBe(1);
        Phones.Of(AppsServer.Her).ShouldBeEmpty();
        (await StatusAsync(server, host, server.SessionFor(AppsServer.Her, host))).ShouldBe("webchat");

        Phones.Add(AppsServer.Her, Endpoint("her-phone"), "session-phone");
        await PassAsync(_interval);
        Told().Skip(1).ShouldBe([("her-phone", "her lentils")]);
    }

    public enum ForNow
    {
        Suspended,
        AccountsDown,
        FeatureOff,
        FeatureUnreadable,
        SpacesUnreadable,
        SpacesRefused,
        DevicesUnreadable
    }

    // What only cannot be said now runs nothing, for the author as for anybody, and everything is as it was
    // afterwards.
    [Theory]
    [InlineData(ForNow.Suspended)]
    [InlineData(ForNow.AccountsDown)]
    [InlineData(ForNow.FeatureOff)]
    [InlineData(ForNow.FeatureUnreadable)]
    [InlineData(ForNow.SpacesUnreadable)]
    [InlineData(ForNow.SpacesRefused)]
    [InlineData(ForNow.DevicesUnreadable)]
    public async Task WhileItCannotBeSaid_NothingRuns_AndNothingIsTurnedOff(ForNow why)
    {
        await using var server = await RunningAsync(TellsNotes);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Him, host), "his-phone");

        void set(bool on)
        {
            SignIns.Suspended = on && why == ForNow.Suspended;
            SignIns.Down = on && why == ForNow.AccountsDown;
            server.Feature.On = !(on && why == ForNow.FeatureOff);
            server.Feature.Down = on && why == ForNow.FeatureUnreadable;
            server.Spaces.Down = on && why == ForNow.SpacesUnreadable;
            server.Spaces.Refuses = on && why == ForNow.SpacesRefused;
            Phones.Down = on && why == ForNow.DevicesUnreadable;
        }

        set(true);
        await PassAsync(_interval);
        Runner.Runs.ShouldBe(0);
        // And says so, since nothing else would: each run waits for its next turn.
        ServerLogs.Messages.ShouldContain(m => m.Contains(why == ForNow.DevicesUnreadable
            ? "devices could not be read" : "cannot be made now"));

        set(false);
        await PassAsync(_interval);
        Told().ShouldBe([("her-phone", "her lentils"), ("his-phone", "his paella")], ignoreOrder: true);
    }

    // Whatever a call came to, an answer that cannot be sent is refused at once: unanswered, the script would
    // wait out its time. The rest of its calls are answered.
    [Fact]
    public async Task AnAnswerThatCannotBeSent_IsRefusedAtOnce()
    {
        await using var server = await RunningAsync(script: null);
        var runner = server.Services.GetRequiredService<ScriptRunner>();
        var asked = new ConcurrentQueue<string>();
        var deep = Enumerable.Range(0, 80).Aggregate((JsonNode)new JsonArray(), (inner, _) => new JsonArray(inner));

        var end = await runner.RunAsync(
            "const said = await call('deep', {}).then(() => 'answered', (error) => error.errorCode);\nawait call(said, {});",
            (name, _, _) =>
            {
                asked.Enqueue(name);
                return Task.FromResult<ScriptAnswer>(new ScriptAnswer.Value(name == "deep" ? deep : null));
            },
            CancellationToken.None);

        end.Outcome.ShouldBe(ScriptEnd.Done);
        asked.ShouldBe(["deep", "internal_error"]);
    }

    // What is asked may have stopped answering, and a read there may take far longer than a script has: the
    // call is given up in time for the script to handle it, and the run says that one was. One answered in
    // its time, however long the run, says nothing of the kind.
    [Fact]
    public async Task ACallWithNoAnswerInItsTime_IsRefused_InTimeForTheScriptToHandleIt()
    {
        await using var server = await RunningAsync(script: null);
        var runner = server.Services.GetRequiredService<ScriptRunner>();
        var asked = new ConcurrentQueue<string>();
        async Task<ScriptAnswer> answering(string name, JsonNode? _, CancellationToken ct)
        {
            asked.Enqueue(name);
            await (name == "slow" ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask);
            return new ScriptAnswer.Value(null);
        }

        var running = runner.RunAsync(
            "const code = await call('slow', {}).then(() => 'answered', (error) => error.errorCode);\nawait call(`then ${code}`, {});",
            answering, CancellationToken.None);
        await Eventually.Until(() => asked.Contains("slow"), "the slow call to be asked");
        Clock.Advance(server.Settings.Background.CallTimeout);
        var end = await running;
        var prompt = await runner.RunAsync("await call('quick', {});", answering, CancellationToken.None);

        (end.Outcome, end.Stalled).ShouldBe((ScriptEnd.Done, true));
        (prompt.Outcome, prompt.Stalled).ShouldBe((ScriptEnd.Done, false));
        asked.ShouldBe(["slow", "then timeout", "quick"]);
    }

    // However many it makes at once, each is refused in its time: one still waiting for its turn too.
    [Fact]
    public async Task CallsMadeTogether_AreEachRefusedInTheirTime_HoweverManyThereAre()
    {
        await using var server = await RunningAsync(script: null);
        var runner = server.Services.GetRequiredService<ScriptRunner>();
        var said = new ConcurrentQueue<string>();

        var running = runner.RunAsync(
            """
            const refused = (error) => error.errorCode;
            const codes = await Promise.all(Array.from({ length: 6 }, () => call('dead', {}).catch(refused)));
            await call(codes.join(' '), {});
            """,
            async (name, _, ct) =>
            {
                said.Enqueue(name);
                await (name == "dead" ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask);
                return new ScriptAnswer.Value(null);
            },
            CancellationToken.None);
        var limit = server.Settings.Background.CallTimeout;
        await Clock.WaitUntilArmedAsync(limit, previously: 5);
        Clock.Advance(limit);
        var end = await running;

        (end.Outcome, end.Stalled).ShouldBe((ScriptEnd.Done, true));
        said.ShouldContain("timeout timeout timeout timeout timeout timeout");
    }

    // What made it late is the calls the script made beside it, each answered in its time, so this is no sign
    // that anything was not answering.
    [Fact]
    public async Task ACallRefusedForItsWaitBehindItsOwnScripts_IsNoStall()
    {
        await using var server = await RunningAsync(script: null);
        var runner = server.Services.GetRequiredService<ScriptRunner>();
        var slowly = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var said = new ConcurrentQueue<string>();

        var running = runner.RunAsync(
            """
            const slow = Array.from({ length: 4 }, () => call('slow', {}));
            const code = await call('behind', {}).catch((error) => error.errorCode);
            await Promise.all(slow);
            await call(`then ${code}`, {});
            """,
            async (name, _, ct) =>
            {
                said.Enqueue(name);
                await (name switch
                {
                    "slow" => slowly.Task,
                    "behind" => Task.Delay(Timeout.Infinite, ct),
                    _ => Task.CompletedTask
                });
                return new ScriptAnswer.Value(null);
            },
            CancellationToken.None);
        var limit = server.Settings.Background.CallTimeout;
        await Clock.WaitUntilArmedAsync(limit, previously: 4);
        Clock.Advance(limit * 0.9);
        slowly.SetResult();
        await Eventually.Until(
            () => said.Contains("behind") && Runner.SentToRunner.Count(sent => sent.Contains("\"answer\"")) == 4,
            "the slow ones' answers and the last call's turn");
        Clock.Advance(limit * 0.1);
        var end = await running;

        (end.Outcome, end.Stalled).ShouldBe((ScriptEnd.Done, false));
        said.ShouldContain("then timeout");
    }

    // So that whoever reads of one that ran out of time looks at what it waited on, not only at its code.
    [Fact]
    public async Task ARunOutOfTime_SaysWhatItWasWaitingOn_AndHowLongItRan()
    {
        await using var server = await RunningAsync(script: null);
        Runner.Rewriting = RecordingRunner.OutOfTime;
        var runner = server.Services.GetRequiredService<ScriptRunner>();

        var end = await runner.RunAsync(
            "await call('answered', {});\ncall('query', {}); call('query', {}); call('read', {});",
            async (name, _, ct) =>
            {
                await (name == "answered" ? Task.CompletedTask : Task.Delay(Timeout.Infinite, ct));
                return new ScriptAnswer.Value(null);
            },
            CancellationToken.None);

        (end.Outcome, end.Stalled).ShouldBe((ScriptEnd.Deadline, false));
        end.Waiting.ShouldBe(["query", "read"], ignoreOrder: true);
        end.Took.ShouldBe(TimeSpan.FromSeconds(5));
    }

    // The run's time may end while a call of it is still within its own, after other work: that is an outage
    // as much as one that had the whole of its time, once it has gone on for half of it.
    [Theory]
    [InlineData(0.49, false)]
    [InlineData(0.5, true)]
    public async Task ARunOutOfTimeOnACallNotAnswered_LostItsTimeToThat_FromHalfOfWhatACallHas(double ofItsTime, bool stalled)
    {
        await using var server = await RunningAsync(script: null);
        Runner.Rewriting = RecordingRunner.OutOfTime;
        var runner = server.Services.GetRequiredService<ScriptRunner>();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var end = await runner.RunAsync(
            "call('dead', {});\nawait call('meanwhile', {});",
            async (name, _, ct) =>
            {
                if (name == "dead")
                {
                    asked.SetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                }

                await asked.Task;
                Clock.Advance(server.Settings.Background.CallTimeout * ofItsTime);
                return new ScriptAnswer.Value(null);
            },
            CancellationToken.None);

        (end.Outcome, end.Stalled).ShouldBe((ScriptEnd.Deadline, stalled));
        end.Waiting.ShouldBe(["dead"]);
    }

    // What was asked for a run that is over ends as it will, and the run ended as it did.
    [Fact]
    public async Task ACallThatFailsAsItsRunEnds_ChangesNothingOfHowItEnded()
    {
        await using var server = await RunningAsync(script: null);
        var runner = server.Services.GetRequiredService<ScriptRunner>();

        var end = await runner.RunAsync(
            "call('cut off', {});",
            async (_, _, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => { }, TaskScheduler.Default);
                throw new SocketException();
            },
            CancellationToken.None);

        end.Outcome.ShouldBe("threw");
        end.Waiting.ShouldBe(["cut off"]);
    }

    // One device whose push service hangs costs the script neither its time nor the answer that another was
    // told, whichever limit it meets: without that answer its state is not kept, and it would tell them the
    // same at each run until their day is spent.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeviceThatHangs_KeepsNothingFromTheOthers_AndTheyAreToldOnce(bool theCallsOwnLimitIsFirst)
    {
        await using var server = await RunningAsync(
            """
            if (await apps.state.get() !== null) return;
            const { devices } = await apps.notify({ title: 'Once', body: 'once' });
            await apps.state.set(devices);
            """,
            theCallsOwnLimitIsFirst
                ? s => s with { Background = s.Background with { PushTimeout = TimeSpan.FromHours(1) } }
                : null);
        var host = Share(server);
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-phone");
        await TurnOnAsync(server, host, hers, "her-laptop");
        Push.Hanging.Add(Endpoint("her-laptop"));
        var limit = theCallsOwnLimitIsFirst ? server.Settings.Background.CallTimeout : server.Settings.Background.PushTimeout;

        var passing = PassAsync(_interval);
        await Eventually.Until(() => Push.Held == 1, "the hanging push");
        await Clock.AdvancePastLiveAsync(limit, limit);
        await passing;
        await PassAsync(_interval);

        Told().ShouldBe([("her-phone", "once")]);
        Runner.Runs.ShouldBeGreaterThan(1, "a later run found its state");
        Phones.Of(AppsServer.Her).Count.ShouldBe(2, "a device that hangs is still hers");
    }

    // A run already picked may wait for the runner, behind a check: turned off meanwhile, it is not made, and
    // nothing of theirs is asked about for it.
    [Fact]
    public async Task TurnedOffWhileItsRunWaits_ItDoesNotRun()
    {
        await using var server = await RunningAsync(TellsNotes);
        var host = Share(server);
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-phone");
        var turns = server.Services.GetRequiredService<RunnerTurns>();
        var held = await turns.ForACheckAsync(CancellationToken.None);
        var passing = PassAsync(_interval);
        await Eventually.Until(() => turns.Waiting == 1, "the run to wait for the runner");

        (await SaidAsync(await TurnOffAsync(server, host, hers))).ShouldBe("off");
        var asked = SignIns.Renewed.Count;
        held.Dispose();
        await passing;

        Runner.Runs.ShouldBe(0);
        SignIns.Renewed.Count.ShouldBe(asked);
    }

    [Fact]
    public async Task UnsharedFromSomebody_ItRunsForThemNoMore_AndStillForItsAuthor()
    {
        await using var server = await RunningAsync(TellsNotes);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Him, host), "his-phone");

        server.Spaces.Unshare(AppsServer.Her.TenantId);
        await PassAsync(_interval);

        Told().ShouldBe([("her-phone", "her lentils")]);
        Share(server);
        (await StatusAsync(server, host, server.SessionFor(AppsServer.Him, host))).ShouldBe("off");
        Phones.Of(AppsServer.Him).ShouldBe([Endpoint("his-phone")], "losing an app takes no device of WebChat's");
    }

    // The script's reads are the page's own: the same arguments, the same answers.
    [Fact]
    public async Task AScriptsReads_AreThePagesOwn()
    {
        await using var server = await RunningAsync(
            """
            const readme = await apps.blob('/sugary/README.md');
            const answers = {
              query: await apps.query('/sugary', 'select notes from meals', { maxRows: 1 }),
              read: await apps.read('/sugary/README.md', { limit: 3 }),
              glob: await apps.glob('/sugary', 'README*'),
              info: await apps.info('/sugary/README.md'),
              blob: [readme instanceof Blob, readme.size, (await readme.text()).length]
            };
            console.log(JSON.stringify(answers));
            await call('keep', answers);
            """);
        var host = Share(server);
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-phone");

        await PassAsync(_interval);

        // The answers as they went to the script: one for each read, in the order it asked.
        var answered = Runner.SentToRunner.Where(sent => sent.Contains("\"answer\"")).Select(sent => JsonNode.Parse(sent)!).ToList();
        async Task<JsonNode> page(string operation, JsonObject arguments) =>
            JsonNode.Parse(await (await server.ReadAsync(host, operation, arguments, hers)).Content.ReadAsStringAsync())!;
        var blob = await (await server.ReadAsync(host, AppCalls.Operations.Blob, new JsonObject { ["path"] = "/sugary/README.md" }, hers))
            .Content.ReadAsByteArrayAsync();
        answered[0]["value"]!["base64"]!.GetValue<string>().ShouldBe(Convert.ToBase64String(blob));
        JsonNode[] expected =
        [
            await page(AppCalls.Operations.Query, new JsonObject { ["maxRows"] = 1, ["path"] = "/sugary", ["sql"] = "select notes from meals" }),
            await page(AppCalls.Operations.Read, new JsonObject { ["limit"] = 3, ["filePath"] = "/sugary/README.md" }),
            await page(AppCalls.Operations.Glob, new JsonObject { ["basePath"] = "/sugary", ["pattern"] = "README*" }),
            await page(AppCalls.Operations.Info, new JsonObject { ["path"] = "/sugary/README.md" })
        ];
        expected.Select((answer, i) => JsonNode.DeepEquals(answered[i + 1]["value"], answer))
            .ShouldBe(Enumerable.Repeat(true, expected.Length));
        answered[^1]["error"]!["errorCode"]!.GetValue<string>().ShouldBe("permission_denied");
    }

    [Fact]
    public async Task WhatAScriptIsGiven_IsExactlyWhatItIsTaught()
    {
        await using var server = await RunningAsync("await apps.notify({ title: 'Members', body: Object.keys(apps).join() });");
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        await PassAsync(_interval);

        Told().Single().Body.Split(',').ShouldBe(ScriptLibrary.Members, ignoreOrder: true);
    }

    // The example the agent is taught, as it is written there: quiet on its first look and with no change,
    // and telling a change once.
    [Fact]
    public async Task TheSkillsExample_RunsAsItIsWritten()
    {
        var skill = await File.ReadAllTextAsync(Path.Combine(TestHelpers.FindSolutionRoot(), "Domain", "Prompts", "Skills", "apps.md"));
        var section = skill[skill.IndexOf("### Working while closed", StringComparison.Ordinal)..];
        var example = Regex.Match(section, @"```js\n(?<script>.*?)```", RegexOptions.Singleline).Groups["script"].Value;
        example.ShouldContain("apps.state.set");
        await using var server = await RunningAsync(example);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        await PassAsync(_interval * 2);
        Push.Sent.ShouldBeEmpty();
        await SaveMealAsync(AppsServer.Her, "one more");
        await PassAsync(_interval * 2);

        Runner.Runs.ShouldBe(4);
        Push.Sent.ShouldHaveSingleItem().Payload["title"]!.GetValue<string>().ShouldBe("App · Freezer: Meals logged: 2");
        File.Exists(server.Store.ErrorsFile((await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single())).ShouldBeFalse();
    }

    // The bridge is the runner's connection and its few calls: no write is among them whatever the manifest
    // grants, nothing a script says makes it somebody else, and a call it may not make answers the envelope.
    [Fact]
    public async Task AScriptThatSpeaksForItself_WritesNothing_AndIsNobodyElse()
    {
        await using var server = await RunningAsync(
            """
            const tried = [];
            const attempt = async (name, args) => {
              try { const got = await call(name, args); tried.push(`${name}:${JSON.stringify(got.rows ?? got)}`); }
              catch (error) { tried.push(`${name}:${error.errorCode}`); }
            };
            await attempt('create', { filePath: '/sugary/x.json', content: '{}' });
            await attempt('remove', { path: '/sugary/README.md' });
            await attempt('run', { path: '/sugary/x', args: [] });
            await attempt('enable', { endpoint: 'https://push.example.org/his-phone', p256dh: 'x', auth: 'y' });
            await attempt('ask', { text: 'Worth telling?' });
            await attempt('nothing', {});
            await attempt('query', 'not an object');
            await attempt('query', { path: '/sugary', sql: 'select notes from meals', person: 'user-him', viewer: 'user-him' });
            await attempt('notify', { title: 'x', userId: 'user-him' });
            await attempt('notify', { title: 'x', path: '//evil.example/' });
            const shown = [typeof apps.create, typeof apps.run, typeof apps.ask, typeof apps.notifications].join(' ');
            for (const [i, line] of tried.entries()) await apps.notify({ title: `${i}`, body: line });
            await apps.notify({ title: 'members', body: shown });
            """, writes: ["/sugary"]);
        var host = Share(server, new AppReach { Reads = ["/sugary"], Writes = ["/sugary"] });
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Him, host, "his-session"), "his-phone");
        SignIns.End("his-session");

        await PassAsync(_interval);

        var hers = Push.Sent.OrderBy(sent => int.TryParse(sent.Payload["title"]!.GetValue<string>()["App · Freezer: ".Length..], out var n) ? n : 99)
            .Select(sent => sent.Payload["body"]!.GetValue<string>()).ToList();
        hers.Take(7).ShouldBe([
            "create:permission_denied", "remove:permission_denied", "run:permission_denied", "enable:permission_denied",
            "ask:permission_denied", "nothing:permission_denied", "query:invalid_argument"
        ]);
        hers[7].ShouldNotContain("paella");
        hers.Skip(8).Take(2).ShouldBe(["notify:invalid_argument", "notify:invalid_argument"]);
        hers[^1].ShouldBe("undefined undefined undefined undefined");
        Push.Sent.ShouldAllBe(sent => sent.Endpoint == Endpoint("her-phone"));
        (await server.ReadAsync(host, AppCalls.Operations.Info, new JsonObject { ["path"] = "/sugary/README.md" },
            server.SessionFor(AppsServer.Her, host))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // Where the same app's page may write, approved by an owner, its script may not: the files are as they
    // were, and the page's own write shows that they need not have been.
    [Fact]
    public async Task WhereItsPageMayWrite_AScriptStillChangesNothing()
    {
        await using var server = await RunningAsync(
            """
            const tried = [];
            for (const [name, args] of [
              ['create', { filePath: '/notes/new.md', content: 'from the script' }],
              ['edit', { filePath: '/notes/kept.md', edits: [{ oldString: 'as it was', newString: 'changed' }] }],
              ['move', { sourcePath: '/notes/kept.md', destinationPath: '/notes/moved.md' }],
              ['remove', { path: '/notes/kept.md' }]
            ]) {
              try { await call(name, args); tried.push('went through'); } catch (error) { tried.push(error.errorCode); }
            }
            await apps.notify({ title: 'Tried', body: tried.join(' ') });
            """, writes: ["/notes"]);
        var host = Share(server, new AppReach { Reads = ["/sugary"], Writes = ["/notes"] });
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-phone");

        await PassAsync(_interval);

        Told().ShouldBe([("her-phone", "permission_denied permission_denied permission_denied permission_denied")]);
        Directory.GetFiles(Notes.Directory).Select(Path.GetFileName).ShouldBe(["kept.md"]);
        (await File.ReadAllTextAsync(Path.Combine(Notes.Directory, "kept.md"))).ShouldBe("as it was");
        (await server.ReadAsync(host, AppCalls.Operations.Create,
            new JsonObject { ["filePath"] = "/notes/new.md", ["content"] = "from the page" }, hers)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await File.ReadAllTextAsync(Path.Combine(Notes.Directory, "new.md"))).ShouldBe("from the page");
    }

    // Nothing that opens anything, nor says whose run it is, is ever sent to where the agent's code runs.
    [Fact]
    public async Task NothingThatOpensAnything_OrSaysWhoseRunItIs_ReachesTheRunner()
    {
        await using var server = await RunningAsync(TellsNotes);
        var host = Share(server);
        var app = (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single();
        var session = server.SessionFor(AppsServer.Her, host, "secret-session");
        await TurnOnAsync(server, host, session, "secret-device");

        await PassAsync(_interval);

        Told().ShouldBe([("secret-device", "her lentils")]);
        var sent = Runner.SentToRunner;
        sent.ShouldContain(message => message.Contains("\"run\""));
        sent.ShouldContain(message => message.Contains("her lentils"), "the read's own answer is what a script is for");
        string[] never =
        [
            "eyJ", "secret", "push.example.org", session, AppsServer.Her.UserId, AppsServer.Her.TenantId, app.Id, host,
            AppsServer.AppsDomain, server.PagesAddress, Agent.Address, Sugary.Endpoint, "Cookie", "Authorization", "Bearer",
            server.Settings.Mcp.SharedSecret, server.Settings.WebPush.PrivateKey!, server.Settings.WebPush.PublicKey!
        ];
        never.Where(secret => sent.Any(message => message.Contains(secret, StringComparison.OrdinalIgnoreCase))).ShouldBeEmpty();
    }

    // However a run goes, the next is due when it would have been, and none is made again before.
    [Fact]
    public async Task ARunThatFails_LeavesTheNextOneDueOnTime()
    {
        await using var server = await RunningAsync(TellsNotes + "\nthrow new Error('after telling');");
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        await PassAsync(_interval);
        Told().Count.ShouldBe(1);
        await PassAsync(_interval);

        Told().Count.ShouldBe(2);
        Runner.Runs.ShouldBe(2);
    }

    // One app's, or one household's, unreadable files are its own trouble: everybody else's scripts run.
    [Fact]
    public async Task WhatCannotBeRead_StopsNobodyElsesRuns()
    {
        await using var server = await RunningAsync(TellsNotes);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        await server.CreateAsync(AppsServer.Her, "/attic/app.json",
            """{"name":"Attic","accentColor":"#abc","description":"First by name.","background":{"script":"background.js","everyMinutes":5}}""");
        await server.CreateAsync(AppsServer.Her, "/attic/index.html", "<p>attic</p>");
        await server.CreateAsync(AppsServer.Her, "/attic/background.js", "await apps.notify({ title: 'x' });");
        (await server.ExecAsync(AppsServer.Her, "/attic", "./publish"))["exitCode"]!.GetValue<int>().ShouldBe(0);
        var attic = (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single(app => app.Slug == "attic");
        await File.WriteAllTextAsync(server.Store.ChoicesFile(attic), "not json");
        var broken = Directory.CreateDirectory(Path.Combine(server.Settings.StoragePath, "a-broken-household", "brokenapp"));
        await File.WriteAllTextAsync(Path.Combine(broken.FullName, "app.meta.json"), "not json");

        await PassAsync(_interval);

        Told().ShouldBe([("her-phone", "her lentils")]);
    }

    // A call this server fails at is refused like any other, so the script goes on rather than waiting out
    // its time, and nothing of how it failed is in the refusal.
    [Fact]
    public async Task ACallThatFailsHere_IsRefused_AndTheRunGoesOn()
    {
        await using var server = await RunningAsync(
            """
            let code = 'none';
            try { await apps.notify({ title: 'x' }); } catch (error) { code = error.errorCode; }
            await call(`after-${code}`, {});
            """);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        var app = (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single();
        await File.WriteAllTextAsync(server.Store.NotifiedFile(app), "not json");

        await PassAsync(_interval);

        var answered = Runner.SentToRunner.Where(sent => sent.Contains("\"answer\"")).ToList();
        answered.Count.ShouldBe(2);
        JsonNode.Parse(answered[0])!["error"]!["errorCode"]!.GetValue<string>().ShouldBe("internal_error");
        answered[0].ShouldNotContain("json", Case.Insensitive);
        Push.Sent.ShouldBeEmpty();
    }

    // A script's notifications are its person's day with the app, and it is told when that is spent.
    [Fact]
    public async Task AScriptsNotifications_AreCountedInThePersonsDay()
    {
        await using var server = await RunningAsync(
            """
            const came = [];
            for (let i = 0; i < 3; i++) {
              try { came.push((await apps.notify({ title: `n${i}`, body: came.join(' ') })).devices); }
              catch (error) { came.push(`${error instanceof apps.NotificationError}:${error.errorCode}:${'freesAt' in error.envelope}`); }
            }
            await call('kept', came);
            if (came.join(' ') !== '1 1 true:quota_exceeded:true') throw new Error(came.join(' '));
            """,
            configure: s => s with { Notifications = s.Notifications with { PerViewerPerDay = 2, PerSessionPerMinute = 1 } });
        var host = Share(server);
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-phone");

        await PassAsync(_interval);

        Push.Sent.Select(sent => sent.Payload["title"]!.GetValue<string>()).ShouldBe(["App · Freezer: n0", "App · Freezer: n1"]);
        await ShouldBeAsync(await SendAsync(server, host, hers), HttpStatusCode.TooManyRequests, "quota_exceeded");
    }

    // An answer past its bound is refused to the script, which can ask for less, and the run goes on.
    [Fact]
    public async Task AnAnswerTooLarge_IsRefused_AndTheRunGoesOn()
    {
        await using var server = await RunningAsync(
            """
            let code = 'none';
            try { await apps.query('/sugary', 'select notes from meals'); } catch (error) { code = error.errorCode; }
            await apps.notify({ title: 'Too large', body: code });
            """, configure: s => s with { Background = s.Background with { MaxAnswerBytes = 20 } });
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        await PassAsync(_interval);

        Told().Select(told => told.Body).ShouldBe(["invalid_argument"]);
    }

    // Without somewhere to run them, or keys to notify with, no script runs, though people have them on
    // from when there were both; a page's notifications need the keys alone.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task WithoutARunner_OrKeys_NoScriptRuns(bool runner, bool keys)
    {
        string host;
        var copy = Path.Combine(Path.GetTempPath(), "apps-tests", Guid.NewGuid().ToString("N"));
        await using (var before = await RunningAsync(TellsNotes))
        {
            host = Share(before);
            (await TurnOnAsync(before, host, before.SessionFor(AppsServer.Her, host), "her-phone")).StatusCode.ShouldBe(HttpStatusCode.OK);
            CopyDirectory(before.Settings.StoragePath, copy);
        }

        await using var server = await StartAsync(
            s => s with
            {
                StoragePath = copy,
                AgentUrl = Agent.Address,
                Background = s.Background with { Runner = runner ? Runner.Address : "", Poll = _poll },
                WebPush = keys ? s.WebPush : new WebPushConfig()
            },
            services: services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock)));
        Share(server);
        var hers = server.SessionFor(AppsServer.Her, host);

        for (var step = 0; step < EveryMinutes * 2; step++)
        {
            Clock.Advance(_poll);
            await Eventually.Settle();
        }

        Runner.Runs.ShouldBe(0);
        (await SendAsync(server, host, hers)).IsSuccessStatusCode.ShouldBe(keys);
    }
}