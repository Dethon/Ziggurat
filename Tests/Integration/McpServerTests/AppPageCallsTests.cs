using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Tools;
using McpServerApps.Checks;
using McpServerApps.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// What every call of an app's page meets, whichever it is, over the origin as a browser makes it: who may make one,
// how much it may carry and how often, what a check's is answered with and what the check keeps of it. What each does
// for its viewer is its own tests'.
public sealed class AppPageCallsTests : AppsNotificationsDriver, IAsyncLifetime
{
    // A call a page may make: a body it takes, what `--refuse` calls it (an error report is refused by no check) and
    // the most its body may be.
    private sealed record Call(string Path, string Body, string? Kind, int Bound);

    private static readonly IReadOnlyList<Call> _calls = Calls(new AppsSettings { AppsDomain = AppsServer.AppsDomain });

    // Every call asks the accounts service who the viewer is. Less than nothing: this machine's clock steps back by a
    // second or two now and then, and an assertion kept for no time at all was young again.
    private static readonly TimeSpan _notKept = -TimeSpan.FromHours(1);

    // Those a page may make only so often: the rest are not counted.
    private static readonly IReadOnlyList<string> _counted =
    [
        .. AppCalls.Operations.Writes.Select(write => $"{AppCalls.OriginPath}/{write}"),
        $"{AppNotifications.OriginPath}/{AppNotifications.Operations.Notify}",
        $"{AppViewerSettings.OriginPath}/{AppViewerSettings.Operations.Set}", AppErrors.OriginPath
    ];

    private readonly ConcurrentQueue<(string Operation, string Path)> _forwarded = new();
    private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private StubAgent _agent = null!;

    public async Task InitializeAsync() =>
        _agent = await StubAgent.StartAsync(async (operation, arguments) =>
        {
            var path = arguments["filePath"] ?? arguments["path"];
            _forwarded.Enqueue((operation, path?.GetValue<string>() ?? ""));
            if (path?.GetValue<string>() == Held)
            {
                await _held.Task;
            }

            return path?.GetValue<string>() == Refused
                ? Results.Json(ToolError.PermissionDenied("Not yours.", "Ask them.").ToNode(), statusCode: StatusCodes.Status422UnprocessableEntity)
                : Results.Json(new { });
        });

    public async Task DisposeAsync()
    {
        _held.TrySetResult();
        await _agent.DisposeAsync();
    }

    // Every app shares one domain, so a sibling app's page can make its viewer's browser post here with this origin's
    // cookie. Whoever may not make a call learns nothing by trying: not whether the app is there, nor that it was, nor
    // what a call takes. It is the answer a page they may not open gets too.
    [Fact]
    public async Task ACallByWhoeverMayNotOpenTheApp_OrFromAnotherOriginsPage_IsAnsweredAsOneOfAnAppThatIsNotThere()
    {
        await using var server = await ServerAsync();
        var id = await FreezerAsync(server);
        var (published, preview) = (server.Published("freezer", id), server.Preview("freezer", id));
        var goneId = AppsServer.IdIn(await server.AppAsync(AppsServer.Her, "gone"));
        await server.CallAsync("fs_delete", new() { ["path"] = "/gone" }, AppsServer.TurnOf(AppsServer.Her));
        var (nowhere, gone) = (server.Published("freezer", "zzzzzz"), server.Preview("gone", goneId));
        var hers = server.SessionFor(AppsServer.Her, published);
        (string Host, string? Session, string? Origin)[] refused =
        [
            (published, null, null),
            (published, "no-such-session", null),
            (published, server.SessionFor(AppsServer.Him, published), null),
            (published, server.SessionFor(AppsServer.Neighbour, published), null),
            (preview, server.SessionFor(AppsServer.Him, preview), null),
            (published, server.SessionFor(AppsServer.Her, preview), null),
            (preview, hers, null),
            (published, hers, $"https://{server.Published("other", "abc123")}"),
            (published, hers, "null"),
            (published, hers, ""),
            (gone, server.SessionFor(AppsServer.Her, gone), null),
            ($"freezer.{AppsServer.AppsDomain}", null, null)
        ];

        var unknown = await AnswerOfAsync(server.GetAsync(published, "/missing.css", server.SessionFor(AppsServer.Him, published)));
        unknown.ShouldStartWith("404 ");

        foreach (var call in _calls)
        {
            (await AnswerOfAsync(server.PostAsync(nowhere, call.Path, call.Body, server.SessionFor(AppsServer.Her, nowhere))))
                .ShouldBe(unknown, call.Path);
            (await AnswerOfAsync(server.PostAsync(published, call.Path, "[", server.SessionFor(AppsServer.Him, published))))
                .ShouldBe(unknown, call.Path);
            foreach (var (host, session, origin) in refused)
            {
                (await AnswerOfAsync(server.PostAsync(host, call.Path, call.Body, session, origin)))
                    .ShouldBe(unknown, $"{call.Path} on {host} from {origin ?? "itself"}");
            }
        }

        _forwarded.ShouldBeEmpty();
        Push.Sent.ShouldBeEmpty();
        var app = (await server.Store.FindAsync(id, CancellationToken.None))!;
        foreach (var kept in new[] { server.Store.ErrorsFile(app), server.Store.ViewerSettingsFile(app), server.Store.ChoicesFile(app) })
        {
            File.Exists(kept).ShouldBeFalse(kept);
        }
    }

    // What is no call is what an app that is not there answers, however it is spelled. `create?` was taken for a read,
    // so forwarded past the session's writes a minute and a check's record as the create the agent then read of it.
    [Theory]
    [InlineData("/_vfs/create%3F")]
    [InlineData("/_vfs/create%23")]
    [InlineData("/_vfs/create%20")]
    [InlineData("/_vfs/CREATE")]
    [InlineData("/_VFS/create")]
    [InlineData("/_vfs//create")]
    [InlineData("/_vfs/copy")]
    [InlineData("/_vfs/")]
    [InlineData("/_vfs")]
    [InlineData("/_ask/")]
    [InlineData("/_notifications/devices")]
    [InlineData("/_notifications/")]
    [InlineData("/_settings/remove")]
    [InlineData("/_settings/")]
    [InlineData("/_errors/")]
    [InlineData("/")]
    public async Task WhatIsNoCall_IsTheOne404_AndNothingIsForwarded(string path)
    {
        await using var server = await ServerAsync();
        var (host, nowhere) = (server.Published("freezer", await FreezerAsync(server)), server.Published("freezer", "zzzzzz"));

        var answer = await AnswerOfAsync(
            server.PostAsync(host, path, """{"filePath":"/freezer/a.md"}""", server.SessionFor(AppsServer.Her, host)));

        _forwarded.ShouldBeEmpty();
        answer.ShouldBe(await AnswerOfAsync(server.PostAsync(nowhere, path, "{}", server.SessionFor(AppsServer.Her, nowhere))));
    }

    // Only a POST is a call: a browser going to one's address opens a page of the app's, which has none there.
    [Fact]
    public async Task ACallsPath_IsNoPage()
    {
        await using var server = await ServerAsync();
        var host = server.Published("freezer", await FreezerAsync(server));

        foreach (var call in _calls)
        {
            (await server.GetAsync(host, call.Path, server.SessionFor(AppsServer.Her, host))).StatusCode
                .ShouldBe(HttpStatusCode.NotFound, call.Path);
        }

        _forwarded.ShouldBeEmpty();
    }

    // Who is asking is settled before whether the app is there: while they cannot be checked, each call is told so of
    // an app that is there, one that is not and one of somebody else's alike.
    [Fact]
    public async Task WhileWhoIsAskingCannotBeChecked_ACallIsToldSo_WhetherOrNotTheAppIsThere()
    {
        await using var server = await ServerAsync(s => s with { Sessions = s.Sessions with { AssertionKept = _notKept } });
        var host = server.Published("freezer", await FreezerAsync(server));
        SignIns.Down = true;

        foreach (var call in _calls)
        {
            var there = await AnswerOfAsync(server.PostAsync(host, call.Path, call.Body, server.SessionFor(AppsServer.Her, host)));
            there.ShouldStartWith("503 ");
            foreach (var (elsewhere, person) in new[] { (server.Published("freezer", "zzzzzz"), AppsServer.Her), (host, AppsServer.Neighbour) })
            {
                (await AnswerOfAsync(server.PostAsync(elsewhere, call.Path, call.Body, server.SessionFor(person, elsewhere))))
                    .ShouldBe(there, call.Path);
            }
        }

        _forwarded.ShouldBeEmpty();
    }

    // An outage is no unsharing: a member of the household is told that whether they may open the app is not known now.
    [Fact]
    public async Task WhileTheSpacesCannotBeRead_AMembersCallIsToldSo_AndTheAuthorsIsCarriedOut()
    {
        await using var server = await ServerAsync();
        var host = server.Published("freezer", await FreezerAsync(server));
        server.Spaces.Down = true;

        foreach (var call in _calls)
        {
            (await AnswerOfAsync(server.PostAsync(host, call.Path, call.Body, server.SessionFor(AppsServer.Him, host))))
                .ShouldStartWith("503 ", customMessage: call.Path);
        }

        _forwarded.ShouldBeEmpty();
        (await server.PostAsync(host, "/_vfs/read", "{}", server.SessionFor(AppsServer.Her, host))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // An answer is one viewer's: kept by nobody between, and no page of its own. An error report's, which only its
    // status says anything in, is that alone once its app is open.
    [Fact]
    public async Task ACallsAnswer_IsKeptByNobody_AndIsNoPage()
    {
        await using var server = await ServerAsync(s => s with { Sessions = s.Sessions with { AssertionKept = _notKept } });
        var id = await FreezerAsync(server);
        var (host, preview) = (server.Published("freezer", id), server.Preview("freezer", id));
        async Task guardedAsync(Call call, Task<HttpResponseMessage> sent, string because)
        {
            using var answer = await sent;
            string? said(string header) => answer.Headers.TryGetValues(header, out var values) ? values.Single() : null;
            (said("Cache-Control"), said("X-Content-Type-Options"), said("Referrer-Policy"))
                .ShouldBe(("no-store", "nosniff", "no-referrer"), $"{call.Path} {because}");
            said("Content-Security-Policy").ShouldNotBeNull().ShouldStartWith("default-src", customMessage: $"{call.Path} {because}");
        }

        foreach (var call in _calls)
        {
            var hers = server.SessionFor(AppsServer.Her, host);
            var check = server.CheckSessionFor(AppsServer.Her, preview, "call-token", server.Clock.GetUtcNow().AddMinutes(5));
            await guardedAsync(call, server.PostAsync(host, call.Path, call.Body, null), "by nobody");
            foreach (var (on, session, body) in new[] { (host, hers, call.Body), (host, hers, "["), (preview, check, call.Body) })
            {
                if (call.Path != AppErrors.OriginPath)
                {
                    await guardedAsync(call, server.PostAsync(on, call.Path, body, session), body);
                    continue;
                }

                using var bare = await server.PostAsync(on, call.Path, body, session);
                bare.Headers.Select(header => header.Key).ShouldBe(["Date", "Server"], ignoreOrder: true);
                bare.Content.Headers.ContentType.ShouldBeNull();
            }

            SignIns.Down = true;
            await guardedAsync(call, server.PostAsync(host, call.Path, call.Body, hers), "by who cannot be checked");
            SignIns.Down = false;
        }
    }

    // A body over its call's bound is never held, whether or not its length is said first; one at it is taken.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABodyOverItsCallsBound_IsRefused_AndOneAtItIsNot(bool lengthSaid)
    {
        await using var server = await ServerAsync();
        var host = server.Published("freezer", await FreezerAsync(server));

        foreach (var call in _calls)
        {
            async Task<HttpStatusCode> sizedAsync(int bytes)
            {
                var body = Encoding.UTF8.GetBytes(call.Body.PadRight(bytes));
                using HttpContent content = lengthSaid ? new ByteArrayContent(body) : new StreamContent(new UnsizedStream(body));
                using var answer = await server.PostAsync(host, call.Path, content, server.SessionFor(AppsServer.Her, host));
                return answer.StatusCode;
            }

            (await sizedAsync(call.Bound + 1)).ShouldBe(HttpStatusCode.BadRequest, call.Path);
            (await sizedAsync(call.Bound)).ShouldNotBe(HttpStatusCode.BadRequest, call.Path);
        }
    }

    // A string a page cut through an emoji spells half a character, which no text here holds: refused as malformed, as
    // what is remembered and what a script says are, before anything reads it.
    [Fact]
    public async Task ABodySpellingHalfACharacter_IsRefused_AndForwardedNowhere()
    {
        await using var server = await ServerAsync();
        var host = server.Published("freezer", await FreezerAsync(server));

        foreach (var call in _calls.Where(call => call.Body.EndsWith("\"}", StringComparison.Ordinal)))
        {
            using var answer = await server.PostAsync(
                host, call.Path, $"{call.Body[..^2]}\\ud83c\"}}", server.SessionFor(AppsServer.Her, host));
            answer.StatusCode.ShouldBe(HttpStatusCode.BadRequest, call.Path);
        }

        using var form = await server.AskWithImagesAsync(host, """{"text":"\ud83c"}""", [], server.SessionFor(AppsServer.Her, host));
        await ShouldBeAsync(form, HttpStatusCode.BadRequest, ToolError.Codes.InvalidArgument);
        _forwarded.ShouldBeEmpty();
    }

    // A body naming one thing twice is two: neither is forwarded, and a check lists it refused.
    [Fact]
    public async Task ABodyNamingAnArgumentTwice_IsRefused_AndForwardedNowhere()
    {
        await using var server = await ServerAsync();
        var id = await FreezerAsync(server);
        var (host, preview) = (server.Published("freezer", id), server.Preview("freezer", id));
        var record = new CheckRecord();
        var viewport = record.Begin();
        var check = server.CheckSessionFor(AppsServer.Her, preview, "call-token", server.Clock.GetUtcNow().AddMinutes(5), record);

        foreach (var (on, session) in new[] { (host, server.SessionFor(AppsServer.Her, host)), (preview, check) })
        {
            using var answer = await server.PostAsync(
                on, $"{AppCalls.OriginPath}/{AppCalls.Operations.Create}", """{"filePath":"/freezer/a.md","filePath":"/elsewhere/b.md"}""", session);
            await ShouldBeAsync(answer, HttpStatusCode.BadRequest, ToolError.Codes.InvalidArgument);
        }

        _forwarded.ShouldBeEmpty();
        viewport.Listed<AppWriteEntry>(10).ShouldHaveSingleItem().ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
    }

    // One broken loop is one session, which is told how many it may make and may again once the minute is out, and what
    // it spends of one kind of call it spends of no other. A check's is each viewport's own, so a page behaves as it
    // would at any one size, and a check's reports are counted nowhere.
    [Fact]
    public async Task ACountedCall_IsRefusedPastItsMinute_CountedForEachKindAndSession_AndInACheckForEachViewport()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var server = await ServerAsync(s => s with
        {
            Writes = s.Writes with { PerSessionPerMinute = 2 },
            Notifications = s.Notifications with { PerSessionPerMinute = 2 },
            ViewerSettings = s.ViewerSettings with { PerSessionPerMinute = 2 },
            Errors = s.Errors with { PerSessionPerMinute = 2 }
        }, clock);
        var id = await FreezerAsync(server);
        var (host, preview) = (server.Published("freezer", id), server.Preview("freezer", id));
        var record = new CheckRecord();
        var check = server.CheckSessionFor(AppsServer.Her, preview, "call-token", server.Clock.GetUtcNow().AddMinutes(5), record);
        // Each kind by one of its calls, and a write by two, which share the writes' minute.
        var kinds = _calls.GroupBy(call => call.Kind).Select(kind => kind.Where(call => _counted.Contains(call.Path)).ToList())
            .Where(kind => kind.Count > 0).ToList();
        async Task<IReadOnlyList<int>> threeOfEachAsync(string on, string session)
        {
            var answers = new List<int>();
            foreach (var call in kinds.SelectMany(kind => new[] { kind[0], kind[^1], kind[0] }))
            {
                using var answer = await server.PostAsync(on, call.Path, call.Body, session);
                answers.Add((int)answer.StatusCode);
            }

            return answers;
        }

        var session = server.SessionFor(AppsServer.Her, host);
        var viewers = await threeOfEachAsync(host, session);
        var anothers = await threeOfEachAsync(host, server.SessionFor(AppsServer.Her, host));
        record.Begin();
        var first = await threeOfEachAsync(preview, check);
        record.Begin();
        var second = await threeOfEachAsync(preview, check);

        viewers.Where((_, i) => i % 3 == 2).ShouldAllBe(status => status == 429);
        viewers.Where((_, i) => i % 3 != 2).ShouldNotContain(429);
        anothers.ShouldBe(viewers);
        first.ShouldBe([.. viewers.SkipLast(1), 204]);
        second.ShouldBe(first);
        foreach (var call in _calls.Where(call => !_counted.Contains(call.Path)))
        {
            (await server.PostAsync(host, call.Path, call.Body, session)).StatusCode.ShouldNotBe(HttpStatusCode.TooManyRequests, call.Path);
        }

        _forwarded.Clear();
        foreach (var call in kinds.Select(kind => kind[0]))
        {
            using var past = await server.PostAsync(host, call.Path, call.Body, session);
            if (call.Path != AppErrors.OriginPath)
            {
                await ShouldBeAsync(past, HttpStatusCode.TooManyRequests, ToolError.Codes.RateLimited);
                (await past.Content.ReadAsStringAsync()).ShouldContain(" 2 ", customMessage: call.Path);
            }
        }

        _forwarded.ShouldBeEmpty();
        clock.Advance(TimeSpan.FromMinutes(1));
        (await threeOfEachAsync(host, session)).ShouldBe(viewers);
    }

    // `--refuse`: as a household that does not answer, before anything is forwarded, asked, told, kept or counted.
    [Fact]
    public async Task ACallItsCheckRefuses_IsAnsweredSo_AndNothingComesOfIt()
    {
        await using var server = await ServerAsync(s => s with { Writes = s.Writes with { PerSessionPerMinute = 1 } });
        var id = await FreezerAsync(server);
        var preview = server.Preview("freezer", id);
        var record = new CheckRecord(refused: CheckRefusals.Kinds);
        var viewport = record.Begin();
        var check = server.CheckSessionFor(AppsServer.Her, preview, "call-token", server.Clock.GetUtcNow().AddMinutes(5), record);

        foreach (var call in _calls.Where(call => call.Kind is not null))
        {
            using var refused = await server.PostAsync(preview, call.Path, call.Body, check);
            await ShouldBeAsync(refused, HttpStatusCode.UnprocessableEntity, ToolError.Codes.TransientDependency);
            (await refused.Content.ReadAsStringAsync()).ShouldContain($"{CheckRefusals.Flag} {call.Kind}", customMessage: call.Path);
        }

        (await server.PostAsync(preview, AppErrors.OriginPath, "{}", check)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        _forwarded.ShouldBeEmpty();
        // The settings are the one kind with no place of their own in the report: refused, they are failed requests.
        _calls.Where(call => !viewport.Lists(call.Path, 422)).Select(call => call.Kind).Distinct()
            .ShouldBe([AppErrors.Kinds.Settings, null]);
        viewport.NotificationsOn.ShouldBeFalse();
        viewport.Settings.ShouldBeNull();
        viewport.Listed<AppWriteEntry>(100).Select(write => (write.Operation, write.Path!, write.ErrorCode!)).ShouldBe(
            AppCalls.Operations.Writes.Select(write => (write, "/freezer", ToolError.Codes.TransientDependency)));
        viewport.Listed<AppNotificationEntry>(100).Select(told => (told.Operation, told.ErrorCode!)).ShouldBe(
            AppNotifications.Operations.All.Skip(1).Select(told => (told, ToolError.Codes.TransientDependency)));
    }

    // A check lists what was refused as what was asked, and why, whatever refused it before it was looked at: a notify
    // refused so was listed as nothing but its code, of a page sending several.
    [Theory]
    [InlineData("the check", ToolError.Codes.TransientDependency)]
    [InlineData("the rate", ToolError.Codes.RateLimited)]
    [InlineData("a deployment without keys", ToolError.Codes.UnsupportedOperation)]
    public async Task ACallRefusedUnread_IsListedAsWhatWasAsked(string by, string errorCode)
    {
        await using var server = await ServerAsync(s => s with
        {
            Notifications = s.Notifications with { PerSessionPerMinute = by == "the rate" ? 0 : 10 },
            WebPush = by == "a deployment without keys" ? new WebPushConfig() : Keys()
        });
        var preview = server.Preview("freezer", await FreezerAsync(server));
        var record = new CheckRecord(refused: by == "the check" ? [AppErrors.Kinds.Notify] : []);
        var viewport = record.Begin();
        var check = server.CheckSessionFor(AppsServer.Her, preview, "call-token", server.Clock.GetUtcNow().AddMinutes(5), record);

        await server.PostAsync(preview, $"{AppNotifications.OriginPath}/{AppNotifications.Operations.Notify}",
            """{"title":"Freezer","body":"It is at -8 °C","path":"/today","tag":"freezer"}""", check);

        var told = viewport.Listed<AppNotificationEntry>(10).ShouldHaveSingleItem();
        (told.ErrorCode, told.Title, told.Body, told.Path, told.Tag)
            .ShouldBe((errorCode, "Freezer", "It is at -8 °C", "/today", "freezer"));
    }

    // What a check's page wrote is on its record before the page is answered, under the viewport it arrived in however
    // late it is answered; `apps.writes()` waits for one still being answered, and a check's end for every one.
    [Fact]
    public async Task AChecksWrite_IsKeptBeforeItIsAnswered_InTheViewportItArrivedIn()
    {
        await using var server = await ServerAsync();
        var preview = server.Preview("freezer", await FreezerAsync(server));
        var record = new CheckRecord();
        var first = record.Begin();
        var check = server.CheckSessionFor(AppsServer.Her, preview, "call-token", server.Clock.GetUtcNow().AddMinutes(5), record);

        var writing = server.PostAsync(preview, "/_vfs/create", new JsonObject { ["filePath"] = Held }.ToJsonString(), check);
        await Eventually.Until(() => _forwarded.Any(), "the write to be forwarded");
        var (answered, settled) = (first.AnsweredAsync(), record.SettledAsync());
        var second = record.Begin();
        (answered.IsCompleted, settled.IsCompleted).ShouldBe((false, false));
        second.AnsweredAsync().IsCompleted.ShouldBeTrue();
        _held.SetResult();
        (await writing).StatusCode.ShouldBe(HttpStatusCode.OK);

        first.Listed<AppWriteEntry>(10).ShouldHaveSingleItem().Path.ShouldBe(Held);
        second.Listed<AppWriteEntry>(10).ShouldBeEmpty();
        await answered.WaitAsync(TimeSpan.FromSeconds(30));
        await settled.WaitAsync(TimeSpan.FromSeconds(30));
    }

    // What a check's page was refused is on its record too, as asked and as answered: a read by its path, an ask by its
    // text, an ask with images' as any other's.
    [Fact]
    public async Task AChecksRefusedReadsAndAsks_AreKept_AsAskedAndAsAnswered()
    {
        await using var server = await ServerAsync();
        var preview = server.Preview("freezer", await FreezerAsync(server));
        var record = new CheckRecord();
        var viewport = record.Begin();
        var check = server.CheckSessionFor(AppsServer.Her, preview, "call-token", server.Clock.GetUtcNow().AddMinutes(5), record);

        await server.ReadAsync(preview, AppCalls.Operations.Read, new JsonObject { ["filePath"] = "/freezer/a.md" }, check);
        await server.ReadAsync(preview, AppCalls.Operations.Read, new JsonObject { ["filePath"] = Refused }, check);
        await server.AskAsync(preview, """{"text":"What is in it?","conversation":"no-such-one"}""", check);
        await server.AskWithImagesAsync(
            preview, $$"""{"text":"{{new string('x', 300)}}"}""", [("a.txt", "text/plain", "no image"u8.ToArray())], check);
        await server.AskAsync(preview, """{"text":"Cut \ud83c"}""", check);

        viewport.Listed<RefusedRead>(10).ShouldBe(
            [new RefusedRead(AppCalls.Operations.Read, Refused, ToolError.Codes.PermissionDenied, "Not yours.")]);
        var (first, second) = (viewport.Listed<FailedAsk>(10)[0], viewport.Listed<FailedAsk>(10)[1]);
        (first.Status, first.Text, first.ErrorCode, first.Hint is null)
            .ShouldBe((410, "What is in it?", ToolError.Codes.ConversationExpired, false));
        (second.Status, second.Text, second.ErrorCode).ShouldBe((400, $"{new string('x', 200)}…", ToolError.Codes.InvalidArgument));
        var cut = viewport.Listed<FailedAsk>(10)[2];
        (cut.Status, cut.Text, cut.ErrorCode).ShouldBe((400, "Cut \ufffd", ToolError.Codes.InvalidArgument));
    }

    // An ask may take a turn's length: `apps.writes()` never waits for one, and a check's end does.
    [Fact]
    public async Task AChecksAsk_HoldsTheChecksEnd_AndNoReadOfWhatWasWritten()
    {
        await using var server = await ServerAsync();
        var agent = await server.AgentAsync();
        var preview = server.Preview("freezer", await FreezerAsync(server));
        var record = new CheckRecord();
        var first = record.Begin();
        var check = server.CheckSessionFor(AppsServer.Her, preview, "call-token", server.Clock.GetUtcNow().AddMinutes(5), record);

        var asking = server.AskAsync(preview, """{"text":"Start the timer"}""", check);
        var turn = await AskTurns.NextTurnAsync(agent);
        var settled = record.SettledAsync();
        (first.AnsweredAsync().IsCompleted, settled.IsCompleted).ShouldBe((true, false));
        await AskTurns.SendAsync(agent, turn, ReplyContentType.Data, """[{"operation":"create","path":"/timers/tea","mocked":true}]""");
        await AskTurns.ReplyAsync(agent, turn, "Done.");
        (await asking).StatusCode.ShouldBe(HttpStatusCode.OK);

        first.Listed<CheckAskWrites>(10).ShouldHaveSingleItem().Text.ShouldBe("Start the timer");
        await settled.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private const string Held = "/held";
    private const string Refused = "/refused";

    private static IReadOnlyList<Call> Calls(AppsSettings settings) =>
    [
        .. AppCalls.Operations.Reads.Select(read =>
            new Call($"{AppCalls.OriginPath}/{read}", """{"filePath":"/freezer"}""", AppErrors.Kinds.Read, AppCalls.MaxArgumentBytes)),
        .. AppCalls.Operations.Writes.Select(write => new Call($"{AppCalls.OriginPath}/{write}",
            new JsonObject { [AppCalls.WriteTargets[write].Path] = "/freezer" }.ToJsonString(), AppErrors.Kinds.Write, AppCalls.MaxArgumentBytes)),
        new(AppAsks.OriginPath, """{"text":"Hi"}""", AppErrors.Kinds.Ask, settings.Asks.MaxTextLength * 6 + settings.Asks.MaxSchemaBytes
            + settings.Asks.MaxToolsBytes + 1024),
        new(AppAsks.ResultPath, """{"turn":"t","call":"c","result":1}""", AppErrors.Kinds.Ask, AppAsks.MaxToolResultBytes + 1024),
        .. AppNotifications.Operations.All.Select(operation => new Call($"{AppNotifications.OriginPath}/{operation}",
            operation == AppNotifications.Operations.Notify ? """{"title":"Freezer"}""" : "{}", AppErrors.Kinds.Notify,
            AppNotifications.MaxBodyBytes)),
        new($"{AppViewerSettings.OriginPath}/{AppViewerSettings.Operations.Get}", "{}", AppErrors.Kinds.Settings, 2),
        new($"{AppViewerSettings.OriginPath}/{AppViewerSettings.Operations.Set}", """{"low":70}""", AppErrors.Kinds.Settings,
            settings.ViewerSettings.MaxBytes),
        new(AppErrors.OriginPath, """{"kind":"error","message":"m","route":"/"}""", null, 16 * 1024),
        new(AppAsks.StopPath, """{"turn":"t"}""", null, 1024)
    ];

    private Task<AppsServer> ServerAsync(Func<AppsSettings, AppsSettings>? configure = null, TimeProvider? clock = null) =>
        StartAsync(s => (configure ?? (x => x))(s with { AgentUrl = _agent.Address }),
            services: services => services.Replace(ServiceDescriptor.Singleton(clock ?? TimeProvider.System)));

    // Her published app, which may ask its assistant.
    private static async Task<string> FreezerAsync(AppsServer server)
    {
        var id = AppsServer.IdIn(await server.AppAsync(AppsServer.Her, "freezer"));
        await server.CreateAsync(AppsServer.Her, "/freezer/app.json",
            """
            {"name":"Freezer","accentColor":"#e9601f","description":"Mine.","reads":["/freezer"],"writes":["/freezer/**"],
             "instructions":"asks/freezer.md"}
            """, overwrite: true);
        await server.CreateAsync(AppsServer.Her, "/freezer/asks/freezer.md", "Answer in one word.");
        await server.CreateAsync(AppsServer.Her, "/freezer/index.html", "<h1>Freezer</h1>");
        var published = await server.ExecAsync(AppsServer.Her, "/freezer", "./publish");
        published["exitCode"]!.GetValue<int>().ShouldBe(0, published.ToJsonString());
        return id;
    }

    // All a caller could tell two answers apart by: the status, every header but the time, the body.
    private static async Task<string> AnswerOfAsync(Task<HttpResponseMessage> sent)
    {
        using var answer = await sent;
        var headers = answer.Headers.Concat(answer.Content.Headers).Where(header => header.Key != "Date")
            .Select(header => $"{header.Key}: {string.Join(", ", header.Value)}").Order(StringComparer.Ordinal);
        return $"{(int)answer.StatusCode} {string.Join('\n', headers)}\n\n{await answer.Content.ReadAsStringAsync()}";
    }

    // A body whose length a request does not say, sent in chunks.
    private sealed class UnsizedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}