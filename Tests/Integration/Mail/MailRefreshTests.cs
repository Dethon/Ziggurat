using System.Net;
using Domain.DTOs.Mail;
using McpServerMail.Settings;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;

namespace Tests.Integration.Mail;

// A mailbox after its first copy: what happens in Outlook is here at the next read, without copying it again.
public class MailRefreshTests
{
    private const string Inbox = "/outlook/folders/Bandeja de entrada";

    private static readonly DateTimeOffset _noon = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task WhatHappenedInOutlook_IsSeenAtTheNextRead()
    {
        await using var server = await StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        var renamed = mailbox.AddFolder("Old name");
        var removed = mailbox.AddFolder("Going");
        var read = mailbox.Receive("read", _noon.AddHours(-1));
        var moved = mailbox.Receive("moved", _noon.AddHours(-2));
        var movedBack = mailbox.Receive("moved back", _noon.AddHours(-3), folder: "f-archive");
        var erased = mailbox.Receive("erased", _noon.AddHours(-4));
        mailbox.Receive("in the folder", _noon.AddHours(-5), folder: removed);
        await server.CopyAsync();
        var keys = await KeysAsync(server);

        mailbox.Receive("new", _noon);
        mailbox.Mark(read, read: true);
        mailbox.Move(moved, "f-archive");
        // Its arrival is read before its leaving: the inbox comes first.
        mailbox.Move(movedBack, "f-inbox");
        mailbox.Erase(erased);
        mailbox.Receive("in a new folder", _noon, folder: mailbox.AddFolder("Made"));
        mailbox.RenameFolder(renamed, "New name");
        mailbox.RemoveFolder(removed);
        server.Clock.Advance(TimeSpan.FromMinutes(2));

        (await server.RowsAsync("select folder, subject, is_read from messages order by folder, received desc")).ShouldBe(
        [
            "Archivo | moved | false", "Bandeja de entrada | new | false", "Bandeja de entrada | read | true",
            "Bandeja de entrada | moved back | false", "Made | in a new folder | false"
        ]);
        (await server.QueryAsync("select 1"))["note"].ShouldBeNull();
        (await server.ListAsync("/outlook/folders", "*")).Where(path => path.Contains('N') || path.Contains("Going"))
            .ShouldBe(["/outlook/folders/New name/"]);
        var after = await KeysAsync(server);
        after.Keys.Intersect(keys.Keys).ShouldBe(["read", "moved", "moved back"], ignoreOrder: true);
        after.Keys.Intersect(keys.Keys).ShouldAllBe(subject => after[subject] == keys[subject]);
        // A path from before says where it went to, or that it is gone.
        (await server.InfoAsync($"{Inbox}/{keys["moved"]}"))["hint"]!.GetValue<string>().ShouldContain("/Archivo/");
        (await server.InfoAsync($"{Inbox}/{keys["erased"]}"))["hint"]!.GetValue<string>().ShouldContain("no longer in the mailbox");
    }

    [Fact]
    public async Task ReadAgainWithinTheMinute_OutlookIsNotAsked()
    {
        await using var server = await StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        mailbox.Receive("one", _noon);
        await server.CopyAsync();
        server.Clock.Advance(TimeSpan.FromMinutes(2));
        await server.QueryAsync("select 1");
        var asked = server.Graph.Asked.Count;

        server.Clock.Advance(TimeSpan.FromSeconds(50));
        await server.QueryAsync("select 1");
        await server.ListAsync(Inbox, "*");
        server.Graph.Asked.Count.ShouldBe(asked);

        server.Clock.Advance(TimeSpan.FromSeconds(20));
        await server.QueryAsync("select 1");
        // Its folders, and what changed in each of the six.
        (server.Graph.Asked.Count - asked).ShouldBe(7);
    }

    // And each of them waits for it.
    [Fact]
    public async Task ReadsAtOnce_RefreshOnce()
    {
        await using var server = await StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        mailbox.Receive("one", _noon);
        await server.CopyAsync();
        mailbox.Receive("two", _noon);
        server.Clock.Advance(TimeSpan.FromMinutes(2));
        var asked = server.Graph.Asked.Count;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Graph.Holding = release.Task;

        var reads = Enumerable.Range(0, 5).Select(_ => server.RowsAsync("select count(*) from messages")).ToList();
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        release.SetResult();

        (await Task.WhenAll(reads)).ShouldAllBe(rows => rows.Single() == "2");
        (server.Graph.Asked.Count - asked).ShouldBe(7);
    }

    // Read again from its start: what was deleted while nobody could say so is gone, and the rest keeps its keys.
    [Fact]
    public async Task ACursorOutlookForgot_StartsThatFolderAgain_AndKeysAreKept()
    {
        await using var server = await StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        var erased = mailbox.Receive("erased", _noon.AddHours(1));
        foreach (var day in Enumerable.Range(0, 25))
        {
            mailbox.Receive($"day {day}", _noon.AddDays(-day));
        }

        await server.CopyAsync();
        var before = await KeysAsync(server);

        mailbox.Erase(erased);
        mailbox.Receive("new", _noon.AddHours(2));
        mailbox.LoseCursors();
        server.Clock.Advance(TimeSpan.FromMinutes(2));

        var after = await KeysAsync(server);
        after.Keys.ShouldBe(before.Keys.Except(["erased"]).Append("new"), ignoreOrder: true);
        after.Where(at => at.Key != "new").ShouldAllBe(at => before[at.Key] == at.Value);
        (await server.QueryAsync("select 1"))["note"].ShouldBeNull();
    }

    [Fact]
    public async Task WithOutlookAway_ItAnswersFromTheIndex_AndSaysHowOldItIs()
    {
        await using var server = await StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        mailbox.Receive("one", _noon);
        await server.CopyAsync();
        server.Clock.Advance(TimeSpan.FromMinutes(2));
        await server.QueryAsync("select 1");
        var known = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(server.Clock.GetUtcNow(), "Europe/Madrid");
        mailbox.Receive("two", _noon.AddHours(1));
        server.Clock.Advance(TimeSpan.FromHours(3));
        server.Graph.Failing = (0, int.MaxValue, HttpStatusCode.BadGateway, null);

        var answer = await server.QueryAsync("select count(*) from messages");

        answer["rows"]!.ToJsonString().ShouldBe("[[1]]");
        var note = answer["note"]!.GetValue<string>();
        note.ShouldContain("could not be brought up to date just now");
        new[] { known.AddMinutes(-1), known }.ShouldContain(at => note.Contains($"as it was at {at:yyyy-MM-dd HH:mm}"), note);
        // The next question does not try again at once, and still says so. Nor does a pass that has nothing to ask make it well.
        var asked = server.Graph.Asked.Count;
        await server.CopyAsync();
        (await server.GlobAsync(Inbox, "*"))["note"]!.GetValue<string>().ShouldContain("could not be brought up to date");
        server.Graph.Asked.Count.ShouldBe(asked);

        server.Graph.Failing = default;
        server.Clock.Advance(TimeSpan.FromMinutes(2));
        var well = await server.QueryAsync("select count(*) from messages");
        well["rows"]!.ToJsonString().ShouldBe("[[2]]");
        well["note"].ShouldBeNull();
    }

    // A question waits for so long, and the refresh it began goes on for the next.
    [Fact]
    public async Task ASlowOutlook_HoldsARefreshingQuestionOnlySoLong()
    {
        await using var server = await StartAsync(upkeep => upkeep with { AnswerWithin = TimeSpan.FromMilliseconds(200) });
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        mailbox.Receive("one", _noon);
        await server.CopyAsync();
        mailbox.Receive("two", _noon.AddHours(1));
        server.Clock.Advance(TimeSpan.FromMinutes(2));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Graph.Holding = release.Task;

        var answer = await server.QueryAsync("select count(*) from messages");

        answer["rows"]!.ToJsonString().ShouldBe("[[1]]");
        answer["note"]!.GetValue<string>().ShouldContain("could not be brought up to date");
        release.SetResult();
        await Eventually.Until(async () => (await server.RowsAsync("select count(*) from messages")).Single() == "2", "the refresh to end");
    }

    // The background's part, for a mailbox nobody asks about.
    [Fact]
    public async Task APass_BringsUpToDateWhatNobodyAskedAboutForAWhile()
    {
        await using var server = await StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        mailbox.Receive("one", _noon);
        await server.CopyAsync();
        mailbox.Receive("two", _noon);

        server.Clock.Advance(TimeSpan.FromMinutes(14));
        await server.CopyAsync();
        (await server.KeptAsync()).Messages.ShouldBe(1);

        server.Clock.Advance(TimeSpan.FromMinutes(2));
        await server.CopyAsync();
        (await server.KeptAsync()).Messages.ShouldBe(2);
    }

    // A disabled member's, a suspended household's and an ended sign-in's: nothing is asked, and nothing kept is lost.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task APass_LeavesAloneAMailboxNobodyMayOpen(bool ended, bool stopped)
    {
        await using var server = await StartAsync();
        var (link, mailbox) = server.Links.Link(MailServer.Ana);
        mailbox.Receive("one", _noon);
        await server.CopyAsync();
        server.Links.Change(link with { Ended = ended, Stopped = stopped });
        server.Clock.Advance(TimeSpan.FromHours(1));
        var (asked, lent) = (server.Graph.Asked.Count, server.Links.Lent);

        await server.CopyAsync();

        (server.Graph.Asked.Count, server.Links.Lent).ShouldBe((asked, lent));
        (await server.KeptAsync()).Messages.ShouldBe(1);

        server.Links.Change(link);
        await server.CopyAsync();
        server.Graph.Asked.Count.ShouldBeGreaterThan(asked);
    }

    // The folders its first copy has come to the end of are kept up meanwhile, or the inbox would stand still until the
    // last of a large archive is here.
    [Fact]
    public async Task WhileItsFirstCopyRuns_WhatIsCopiedIsKeptUp()
    {
        await using var server = await StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        mailbox.Receive("one", _noon);
        foreach (var day in Enumerable.Range(0, 40))
        {
            mailbox.Receive($"day {day}", _noon.AddDays(-day), folder: "f-archive");
        }

        // The folders, and each of the six begun.
        server.Graph.Failing = (7, 1, HttpStatusCode.ServiceUnavailable, null);
        await server.CopyAsync();
        mailbox.Receive("two", _noon.AddHours(1));
        server.Clock.Advance(TimeSpan.FromMinutes(2));

        (await server.RowsAsync("select folder, count(*) from messages group by 1 order by 1"))
            .ShouldBe(["Archivo | 10", "Bandeja de entrada | 2"]);
        (await server.QueryAsync("select 1"))["note"]!.GetValue<string>().ShouldContain("still being copied");

        await server.CopyAsync();
        (await server.RowsAsync("select folder, count(*) from messages group by 1 order by 1"))
            .ShouldBe(["Archivo | 40", "Bandeja de entrada | 2"]);
    }

    [Fact]
    public async Task AnAccountWithNoMailbox_IsSaid_AndNotAskedEveryMinute()
    {
        await using var server = await StartAsync();
        server.Links.Link(MailServer.Ana, mailbox: new GraphMailbox { HasNoMailbox = true });

        (await server.QueryAsync("select 1"))["note"]!.GetValue<string>().ShouldContain("has no mailbox");

        var asked = server.Graph.Asked.Count;
        server.Clock.Advance(TimeSpan.FromMinutes(2));
        await server.CopyAsync();
        server.Graph.Asked.Count.ShouldBe(asked);
    }

    [Fact]
    public async Task AMessageThatLeftLongAgo_IsForgotten()
    {
        await using var server = await StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        var erased = mailbox.Receive("erased", _noon);
        mailbox.Receive("kept", _noon);
        await server.CopyAsync();
        mailbox.Erase(erased);
        server.Clock.Advance(TimeSpan.FromHours(1));
        await server.CopyAsync();
        (await server.KeptAsync()).Messages.ShouldBe(2);

        server.Clock.Advance(TimeSpan.FromDays(31));
        await server.CopyAsync();

        (await server.KeptAsync()).Messages.ShouldBe(1);
        (await server.RowsAsync("select subject from messages")).ShouldBe(["kept"]);
    }

    private static Task<MailServer> StartAsync(Func<UpkeepSettings, UpkeepSettings>? upkeep = null) =>
        MailServer.StartAsync(settings => settings with
        {
            Outlook = settings.Outlook with { PageSize = 10 },
            Upkeep = upkeep?.Invoke(settings.Upkeep) ?? settings.Upkeep
        });

    private static async Task<IReadOnlyDictionary<string, string>> KeysAsync(MailServer server) =>
        (await server.RowsAsync("select subject, key from messages"))
        .Select(row => row.Split(" | ")).ToDictionary(row => row[0], row => row[1]);
}