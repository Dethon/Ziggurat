using System.Net;
using McpServerMail.Settings;
using McpServerMail.Sync;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Mail;

// A mailbox's first copy: newest first over all its folders, usable meanwhile, and going on from where it stopped.
public class MailCopyTests
{
    private static readonly DateTimeOffset _noon = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    // Nobody waits for a pass over every mailbox: the question that comes just after linking begins it.
    [Fact]
    public async Task AskedJustAfterLinking_ItAnswersFromTheNewest_AndSaysWhatIsMissing()
    {
        await using var server = await StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        Fill(mailbox, 25);

        var answer = await server.QueryAsync("select count(*), max(subject) from messages");

        answer["rows"]!.ToJsonString().ShouldBe("""[[10,"day 9"]]""");
        answer["note"]!.GetValue<string>().ShouldContain("still being copied");
        (await server.GlobAsync("/outlook/folders/Bandeja de entrada", "*"))["note"]!.GetValue<string>()
            .ShouldContain("only its newest messages");

        await server.CopyAsync();
        var whole = await server.QueryAsync("select count(*) from messages");
        whole["rows"]!.ToJsonString().ShouldBe("[[25]]");
        whole["note"].ShouldBeNull();
    }

    // Outlook failing part way: what is said to be here is, in every folder, and the next pass asks only for the rest.
    [Fact]
    public async Task StoppedPartWay_ItSaysHowFarBackItReaches_AndGoesOnFromThere()
    {
        await using var server = await StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        Fill(mailbox, 40);
        Fill(mailbox, 40, "f-archive");
        // The folders, each of the six begun, and two pages more.
        server.Graph.Failing = (9, 1, HttpStatusCode.ServiceUnavailable, null);

        await server.CopyAsync();

        var note = (await server.QueryAsync("select 1"))["note"]!.GetValue<string>();
        note.ShouldContain("every message since 2026-12-12 13:01 is here");
        (await server.RowsAsync("select folder, count(*) from messages where received >= '2026-12-12' group by 1 order by 1"))
            .ShouldBe(["Archivo | 20", "Bandeja de entrada | 20"]);

        var asked = server.Graph.Asked.Count;
        await server.CopyAsync();

        (await server.RowsAsync("select count(*), count(distinct key) from messages")).ShouldBe(["80 | 80"]);
        (server.Graph.Asked.Count - asked).ShouldBe(4);
    }

    [Fact]
    public async Task AskedToWait_OutlookIsLeftAlone_UntilThen()
    {
        await using var server = await StartAsync();
        Fill(server.Links.Link(MailServer.Ana).Mailbox, 5);
        server.Graph.Failing = (0, 1, HttpStatusCode.TooManyRequests, 3600);
        await server.CopyAsync();
        var asked = server.Graph.Asked.Count;

        await server.CopyAsync();
        await server.QueryAsync("select 1");

        server.Graph.Asked.Count.ShouldBe(asked);
    }

    // Its messages keep their keys, which a conversation may still hold.
    [Fact]
    public async Task ACursorOutlookForgot_StartsTheFolderAgain_OverTheSameKeys()
    {
        await using var server = await StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        Fill(mailbox, 25);
        server.Graph.Failing = (8, 1, HttpStatusCode.ServiceUnavailable, null);
        await server.CopyAsync();
        var before = await server.RowsAsync("select subject, key from messages order by received desc");
        before.Count.ShouldBe(20);

        mailbox.LoseCursors();
        await server.CopyAsync();

        var after = await server.RowsAsync("select subject, key from messages order by received desc");
        after.Count.ShouldBe(25);
        after.Take(20).ShouldBe(before);
    }

    // Moved while its first copy ran, a message is met in both folders and is one.
    [Fact]
    public async Task AMessageMovedMeanwhile_IsOneMessage_WhereItWentTo()
    {
        await using var server = await StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        var moved = mailbox.Receive("moved", _noon);
        Fill(mailbox, 25, "f-archive");
        server.Graph.Failing = (2, 1, HttpStatusCode.ServiceUnavailable, null);
        await server.CopyAsync();
        var key = (await server.RowsAsync("select key from messages where subject = 'moved'")).Single();

        mailbox.Move(moved, "f-archive");
        await server.CopyAsync();

        (await server.RowsAsync("select folder, key from messages where subject = 'moved'")).ShouldBe([$"Archivo | {key}"]);
    }

    [Fact]
    public async Task AFolderRemovedMeanwhile_IsLeftOut_AndTheRestIsCopied()
    {
        await using var server = await StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        var gone = mailbox.AddFolder("Gone");
        Fill(mailbox, 15, gone);
        Fill(mailbox, 15);
        // The folders, and each of the seven begun.
        server.Graph.Failing = (8, 1, HttpStatusCode.ServiceUnavailable, null);
        await server.CopyAsync();

        mailbox.RemoveFolder(gone);
        await server.CopyAsync();

        (await server.RowsAsync("select folder, count(*) from messages group by 1")).ShouldBe(["Bandeja de entrada | 15"]);
        (await server.QueryAsync("select 1"))["note"].ShouldBeNull();
    }

    // One mailbox's trouble is its own.
    [Fact]
    public async Task ASignInThatEnded_IsSaid_AndWhatWasReadStays()
    {
        await using var server = await StartAsync();
        var (link, mailbox) = server.Links.Link(MailServer.Ana);
        Fill(mailbox, 5);
        Fill(server.Links.Link(MailServer.Bruno).Mailbox, 5);
        await server.CopyAsync();

        server.Links.Change(link with { Ended = true });
        await server.CopyAsync();

        var answer = await server.QueryAsync("select count(*) from messages");
        answer["rows"]!.ToJsonString().ShouldBe("[[5]]");
        answer["note"]!.GetValue<string>().ShouldContain("links it again under Mailboxes");
        (await server.QueryAsync("select 1", MailServer.Bruno))["note"].ShouldBeNull();
    }

    // Its person stopped, or its sign-in over, before anything was read of it: Outlook is not asked, nor a way in borrowed.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AMailboxNobodyMayOpen_IsNotAskedAbout(bool ended, bool stopped)
    {
        await using var server = await StartAsync();
        var (link, mailbox) = server.Links.Link(MailServer.Ana);
        Fill(mailbox, 5);
        server.Links.Change(link with { Ended = ended, Stopped = stopped });

        await server.CopyAsync();
        await server.QueryAsync("select 1");

        server.Graph.Asked.ShouldBeEmpty();
        server.Links.Lent.ShouldBe(0);
    }

    [Fact]
    public async Task WhileTheAccountsServiceIsAway_WhatIsKnownIsAnswered()
    {
        await using var server = await StartAsync();
        Fill(server.Links.Link(MailServer.Ana).Mailbox, 5);
        await server.CopyAsync();

        server.Links.Away = true;

        (await server.RowsAsync("select count(*) from messages")).ShouldBe(["5"]);
    }

    // A question never waits past its bound for a mailbox Outlook is slow to open.
    [Fact]
    public async Task ASlowOutlook_HoldsAQuestionOnlySoLong()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await MailServer.StartAsync(settings => settings with
        {
            Upkeep = settings.Upkeep with { AnswerWithin = TimeSpan.FromMilliseconds(50) }
        });
        Fill(server.Links.Link(MailServer.Ana).Mailbox, 5);
        server.Graph.Holding = release.Task;

        var answer = await server.QueryAsync("select count(*) from messages");

        answer["rows"]!.ToJsonString().ShouldBe("[[0]]");
        answer["note"]!.GetValue<string>().ShouldContain("nothing of it is here yet");
        release.SetResult();
        // What the question began goes on, and a pass waits its turn behind it.
        await server.CopyAsync();
        (await server.RowsAsync("select count(*) from messages")).ShouldBe(["5"]);
    }

    // The loop's part: woken by a question about a new mailbox instead of at the next minute.
    [Fact]
    public async Task ANewMailboxAskedAbout_WakesTheNextPass()
    {
        await using var server = await MailServer.StartAsync(settings => settings with
        {
            Upkeep = settings.Upkeep with { Every = TimeSpan.FromHours(1) }
        });
        var wanted = server.Service<MailUpkeep>().WantedAsync(CancellationToken.None);
        Fill(server.Links.Link(MailServer.Ana).Mailbox, 5);
        wanted.IsCompleted.ShouldBeFalse();

        await server.QueryAsync("select 1");

        await wanted.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static Task<MailServer> StartAsync() => MailServer.StartAsync(settings => settings with
    {
        Outlook = settings.Outlook with { PageSize = 10 }
    });

    // One a day, back from the last of the year.
    private static void Fill(GraphMailbox mailbox, int days, string folder = "f-inbox")
    {
        for (var day = 0; day < days; day++)
        {
            mailbox.Receive($"day {day}", _noon.AddDays(-day), folder: folder);
        }
    }
}