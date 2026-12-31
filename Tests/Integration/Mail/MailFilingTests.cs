using System.Net;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Mail;
using Domain.Tools.FileSystem;
using Domain.Tools.Mail.Vfs;
using McpServerMail.Settings;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;

namespace Tests.Integration.Mail;

// Messages put in other folders and marked, one by its directory and many by a condition, and all of it put back.
public class MailFilingTests
{
    private const string Folders = "/outlook/folders";
    private const string Inbox = $"{Folders}/Bandeja de entrada";
    private const string Bank = "Banco <avisos@banco.example>";

    private static readonly DateTimeOffset _noon = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    private static async Task<(MailServer Server, GraphMailbox Mailbox)> StartAsync(Func<FilingSettings, FilingSettings>? filing = null)
    {
        var server = await MailServer.StartAsync(settings => settings with { Filing = filing?.Invoke(settings.Filing) ?? settings.Filing });
        return (server, server.Links.Link(MailServer.Ana).Mailbox);
    }

    [Theory]
    [InlineData("{folder}/{name}")]
    [InlineData("{folder}/{key}")]
    [InlineData("{folder}")]
    public async Task AMessage_IsMovedByItsDirectory_AndPutBack(string to)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var facturas = mailbox.AddFolder("2026", mailbox.AddFolder("Facturas"));
        var id = mailbox.Receive("Tu factura", _noon);
        await server.CopyAsync();
        var from = await server.DirectoryAsync("factura");
        var name = from.Split('/')[^1];
        var key = name.Split(' ')[^1];

        var moved = await server.MoveAsync(from, to.Replace("{folder}", $"{Folders}/Facturas/2026").Replace("{name}", name).Replace("{key}", key));

        moved["status"]!.GetValue<string>().ShouldBe("ok");
        mailbox.FolderOf(id).ShouldBe(facturas);
        // Known here from Outlook's own answer, with nothing asked again.
        var asked = server.Graph.Asked.Count;
        (await server.DirectoryAsync("factura")).ShouldBe($"{Folders}/Facturas/2026/{name}");
        server.Graph.Asked.Count.ShouldBe(asked);
        var note = moved["note"]!.GetValue<string>();
        note.ShouldContain($"/mail{Folders}/Facturas/2026/{name}");

        var undone = await server.RunAsync(note[note.IndexOf("./undo", StringComparison.Ordinal)..].Split(" in ")[0]);

        (undone["state"]!.GetValue<string>(), undone["done"]!.GetValue<int>()).ShouldBe(("ended", 1));
        mailbox.FolderOf(id).ShouldBe("f-inbox");
        (await server.DirectoryAsync("factura")).ShouldBe(from);
    }

    [Fact]
    public async Task AMessageRemoved_IsInDeletedItems_AndNeverErased()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var id = mailbox.Receive("Oferta", _noon);
        await server.CopyAsync();

        var removed = await server.RemoveAsync(await server.DirectoryAsync("Oferta"));
        var again = await server.RemoveAsync(await server.DirectoryAsync("Oferta"));

        removed["message"]!.GetValue<string>().ShouldBe("In Elementos eliminados, not deleted for good.");
        mailbox.FolderOf(id).ShouldBe("f-deleted");
        again["errorCode"]!.GetValue<string>().ShouldBe("invalid_argument");
        await server.RunAsync(removed["note"]!.GetValue<string>()["Undo it with ".Length..].Split(" in ")[0]);
        mailbox.FolderOf(id).ShouldBe("f-inbox");
    }

    [Fact]
    public async Task PartOfAMessage_IsNotMovedOrRemovedAlone()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var id = mailbox.Receive("Tu factura", _noon, files: [new GraphFile("factura.pdf", [1, 2, 3])]);
        await server.CopyAsync();
        var directory = await server.DirectoryAsync("factura");
        foreach (var part in new[] { "message.md", "thread.md", "attachments", "attachments/factura.pdf" })
        {
            JsonNode[] refused =
            [
                await server.RemoveAsync($"{directory}/{part}"),
                await server.MoveAsync($"{directory}/{part}", $"{Folders}/Archivo/{part.Split('/')[^1]}"),
                await server.CallAsync("fs_move_out_check", new() { ["path"] = $"{directory}/{part}" }, MailServer.TurnOf(MailServer.Ana))
            ];
            refused.ShouldAllBe(answer => answer["errorCode"]!.GetValue<string>() == "unsupported_operation");
            refused.ShouldAllBe(answer => answer["hint"]!.GetValue<string>().Contains(directory.Split(' ', StringSplitOptions.None).Last()));
        }

        mailbox.FolderOf(id).ShouldBe("f-inbox");
        (await server.ListAsync("/outlook/operations", "*")).ShouldBeEmpty();
    }

    // What a model gets wrong, each told what would work, and nothing changed.
    [Theory]
    [InlineData("Archivo/otro nombre", "/mail/outlook/folders/Archivo/~k")]
    [InlineData("Facturas/{name}", "The folders are: Bandeja de entrada")]
    [InlineData("../../elsewhere/{name}", "of its own mailbox")]
    [InlineData("Bandeja de entrada/{name}", "already")]
    public async Task AMoveToNowhere_SaysWhereToGo(string to, string says)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var id = mailbox.Receive("Tu factura", _noon);
        await server.CopyAsync();
        var from = await server.DirectoryAsync("factura");
        var path = to.StartsWith("../../", StringComparison.Ordinal) ? $"/{to[6..]}" : $"{Folders}/{to}";

        var refused = await server.MoveAsync(from, path.Replace("{name}", from.Split('/')[^1]));

        $"{refused["message"]} {refused["hint"]}".ShouldContain(says);
        mailbox.FolderOf(id).ShouldBe("f-inbox");
    }

    [Fact]
    public async Task ByACondition_ManyAreFiled_AndSeenFirst()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var facturas = mailbox.AddFolder("Facturas");
        var inInbox = Enumerable.Range(0, 30).Select(i => mailbox.Receive($"recibo {i}", _noon.AddDays(-i), from: Bank)).ToList();
        var archived = mailbox.Receive("viejo", _noon.AddYears(-1), from: Bank, folder: "f-archive");
        var filed = mailbox.Receive("ya está", _noon, from: Bank, folder: facturas);
        var thrown = mailbox.Receive("tirado", _noon, from: Bank, folder: "f-deleted");
        var other = mailbox.Receive("de otro", _noon);
        await server.CopyAsync();

        var would = await server.RunAsync("""./move --to Facturas --where "from_domain = 'banco.example'" --dry-run""");

        would.ToJsonString().ShouldNotContain("operation");
        (would["would"]!.GetValue<string>(), would["messages"]!.GetValue<int>()).ShouldBe(("move to Facturas", 31));
        would["from"]!.ToJsonString().ShouldBe("""{"Bandeja de entrada":30,"Archivo":1}""");
        would["first"]!.AsArray().Count.ShouldBe(10);
        would["first"]![0]!.GetValue<string>().ShouldStartWith("2026-12-31T1300 Banco - recibo 0 ~k");
        would["note"]!.GetValue<string>().ShouldContain("1 in Elementos eliminados");
        mailbox.FolderOf(inInbox[0]).ShouldBe("f-inbox");

        var did = await server.RunAsync("""./move --to Facturas --where "from_domain = 'banco.example'" """);

        (did["state"]!.GetValue<string>(), did["done"]!.GetValue<int>()).ShouldBe(("ended", 31));
        inInbox.Append(archived).Append(filed).ShouldAllBe(id => mailbox.FolderOf(id) == facturas);
        (mailbox.FolderOf(thrown), mailbox.FolderOf(other)).ShouldBe(("f-deleted", "f-inbox"));
        (await server.RowsAsync("select count(*) from messages where folder = 'Facturas'")).ShouldBe(["32"]);

        // Named by its folder, what was thrown away is taken too.
        await server.RunAsync("""./move --to Facturas --where "folder = 'Elementos eliminados'" """);
        mailbox.FolderOf(thrown).ShouldBe(facturas);

        await server.RunAsync(did["undo"]!.GetValue<string>());

        inInbox.ShouldAllBe(id => mailbox.FolderOf(id) == "f-inbox");
        (mailbox.FolderOf(archived), mailbox.FolderOf(filed), mailbox.FolderOf(thrown)).ShouldBe(("f-archive", facturas, facturas));
    }

    [Theory]
    [InlineData("~{key}")]
    [InlineData("'~{key}'")]
    [InlineData("'/mail{path}'")]
    public async Task ByTheirKeys_TheyAreMarked_AndMarkedBack(string spelled)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var id = mailbox.Receive("Tu factura", _noon);
        var other = mailbox.Receive("otra", _noon);
        await server.CopyAsync();
        var path = await server.DirectoryAsync("factura");
        var named = spelled.Replace("{path}", path).Replace("~{key}", path.Split(' ')[^1]);

        var read = await server.RunAsync($"./mark --read {named}");
        var flagged = await server.RunAsync($"./mark --flag {named}");

        (mailbox.IsRead(id), mailbox.IsFlagged(id), mailbox.IsRead(other), mailbox.IsFlagged(other)).ShouldBe((true, true, false, false));
        (await server.RowsAsync("select is_read, is_flagged from messages order by subject")).ShouldBe(["true | true", "false | false"], ignoreOrder: true);
        (await server.RunAsync($"./mark --read {named}"))["note"]!.GetValue<string>().ShouldContain("so already");

        await server.RunAsync(read["undo"]!.GetValue<string>());
        (mailbox.IsRead(id), mailbox.IsFlagged(id)).ShouldBe((false, true));
        await server.RunAsync(flagged["undo"]!.GetValue<string>());
        mailbox.IsFlagged(id).ShouldBeFalse();
    }

    // More than one run changes, however long Outlook takes them, and nothing it had to put off.
    [Fact]
    public async Task TwoThousand_AreFiledByOneCondition_WithinOutlooksLimits_AndUndone()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var facturas = mailbox.AddFolder("Facturas");
        var ids = Enumerable.Range(0, 2100).Select(i => mailbox.Receive($"recibo {i}", _noon.AddMinutes(-i), from: Bank)).ToList();
        await server.CopyAsync();

        var first = await server.RunAsync("./move --to Facturas --where true");

        (first["done"]!.GetValue<int>(), first["more_match"]!.GetValue<int>()).ShouldBe((2000, 100));
        // The newest first.
        ids.Take(2000).ShouldAllBe(id => mailbox.FolderOf(id) == facturas);
        ids.Skip(2000).ShouldAllBe(id => mailbox.FolderOf(id) == "f-inbox");
        server.Graph.MostAtOnce.ShouldBeLessThanOrEqualTo(4);
        server.Graph.Batches.ShouldAllBe(calls => calls <= 20);
        // Each asked for once.
        server.Graph.Asked.Count(address => address.EndsWith("/move", StringComparison.Ordinal)).ShouldBe(2000);

        var second = await server.RunAsync("./move --to Facturas --where true");
        second["done"]!.GetValue<int>().ShouldBe(100);
        second["more_match"].ShouldBeNull();

        // Both, in one go.
        var undone = await server.RunAsync($"./undo {first["operation"]} {second["operation"]}");

        undone["done"]!.GetValue<int>().ShouldBe(2100);
        ids.ShouldAllBe(id => mailbox.FolderOf(id) == "f-inbox");
        (await server.RowsAsync("select folder, count(*) from messages group by 1")).ShouldBe(["Bandeja de entrada | 2100"]);
    }

    [Fact]
    public async Task ThrottledMeanwhile_ItWaits_AndGoesOn()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var ids = Enumerable.Range(0, 60).Select(i => mailbox.Receive($"recibo {i}", _noon.AddMinutes(-i))).ToList();
        await server.CopyAsync();
        server.Graph.Failing = (After: 25, Times: 3, HttpStatusCode.TooManyRequests, RetryAfter: 1);

        (await server.RunAsync("./move --to Archivo --where true"))["done"]!.GetValue<int>().ShouldBe(60);

        ids.ShouldAllBe(id => mailbox.FolderOf(id) == "f-archive");
    }

    [Fact]
    public async Task ASignInThatEndsHalfway_LeavesWhatWasDone_AndUndoCoversThatAlone()
    {
        var (server, mailbox) = await StartAsync(filing => filing with { AtOnce = 20 });
        await using var _ = server;
        var ids = Enumerable.Range(0, 50).Select(i => mailbox.Receive($"recibo {i}", _noon.AddMinutes(-i))).ToList();
        await server.CopyAsync();
        // The token it has opens two batches more, and no other is lent.
        mailbox.OnMoved = moved =>
        {
            if (moved == 40)
            {
                server.Links.Refuse(MailboxRefusal.Ended);
                server.Graph.Refuse(server.Links.LastToken);
            }
        };

        var ran = await server.ExecAsync("./move --to Archivo --where true");

        ran["exitCode"]!.GetValue<int>().ShouldBe(1);
        var stopped = JsonNode.Parse(ran["stdout"]!.GetValue<string>())!;
        // The last ten were asked for, and nothing says yet whether they were made.
        (stopped["state"]!.GetValue<string>(), stopped["done"]!.GetValue<int>(), stopped["unsure"]!.GetValue<int>()).ShouldBe(("stopped", 40, 10));
        stopped["note"]!.GetValue<string>().ShouldContain("links it again");
        mailbox.OnMoved = null;
        server.Links.Refuse(null);
        server.Clock.Advance(TimeSpan.FromMinutes(2));

        (await server.RunAsync(stopped["undo"]!.GetValue<string>()))["done"]!.GetValue<int>().ShouldBe(40);

        ids.ShouldAllBe(id => mailbox.FolderOf(id) == "f-inbox");
        var settled = JsonNode.Parse(await server.TextAsync($"/outlook/operations/{stopped["operation"]}.json"))!;
        (settled["done"]!.GetValue<int>(), settled["to_go"]!.GetValue<int>()).ShouldBe((40, 10));
    }

    // Cut where Outlook has done it and nobody heard, and where it was never asked.
    [Fact]
    public async Task ARestartHalfway_IsSaidOfIt_AndUndoCoversWhatWasReallyDone()
    {
        var (server, mailbox) = await StartAsync(filing => filing with { AtOnce = 20, AnswerWithin = TimeSpan.FromMilliseconds(100) });
        await using var _ = server;
        var ids = Enumerable.Range(0, 50).Select(i => mailbox.Receive($"recibo {i}", _noon.AddMinutes(-i))).ToList();
        await server.CopyAsync();
        var held = new TaskCompletionSource();
        mailbox.OnMoved = moved =>
        {
            if (moved == 30)
            {
                // The batch goes on to its end at Outlook; its answer and all after it wait.
                server.Graph.HoldingAnswers = held.Task;
            }
        };

        var begun = await server.RunAsync("./move --to Archivo --where true");
        begun["state"]!.GetValue<string>().ShouldBe("going on");
        await Eventually.Until(() => mailbox.Moved == 40, "the batch under way to be done");
        await server.RestartAsync();
        held.SetResult();
        server.Graph.HoldingAnswers = Task.CompletedTask;
        mailbox.OnMoved = null;
        server.Clock.Advance(TimeSpan.FromMinutes(2));

        var file = JsonNode.Parse(await server.TextAsync($"/outlook/operations/{begun["operation"]}.json"))!;

        (file["state"]!.GetValue<string>(), file["done"]!.GetValue<int>(), file["to_go"]!.GetValue<int>()).ShouldBe(("stopped", 40, 10));
        file["note"]!.GetValue<string>().ShouldContain("started again");
        (await server.RunAsync($"./undo {begun["operation"]}"))["done"]!.GetValue<int>().ShouldBe(40);
        ids.ShouldAllBe(id => mailbox.FolderOf(id) == "f-inbox");
    }

    [Fact]
    public async Task AnAnswerLostOnTheWay_IsAskedOfTheMailbox_AndNothingIsLeftOut()
    {
        var (server, mailbox) = await StartAsync(filing => filing with { AtOnce = 20 });
        await using var _ = server;
        var ids = Enumerable.Range(0, 50).Select(i => mailbox.Receive($"recibo {i}", _noon.AddMinutes(-i))).ToList();
        await server.CopyAsync();
        server.Graph.LosingAnswers = 1;

        var did = await server.RunAsync("./move --to Archivo --where true");

        (did["state"]!.GetValue<string>(), did["done"]!.GetValue<int>()).ShouldBe(("ended", 50));
        ids.ShouldAllBe(id => mailbox.FolderOf(id) == "f-archive");
        mailbox.Moved.ShouldBe(50);
    }

    [Fact]
    public async Task WhatItsPersonMovedSince_StaysWhereTheyPutIt()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var ids = Enumerable.Range(0, 5).Select(i => mailbox.Receive($"recibo {i}", _noon.AddMinutes(-i))).ToList();
        await server.CopyAsync();
        var did = await server.RunAsync("./move --to Archivo --where true");
        // Just now, and nothing has read the mailbox since.
        mailbox.Move(ids[1], "f-junk");
        mailbox.Erase(ids[2]);

        var undone = await server.RunAsync(did["undo"]!.GetValue<string>());

        (undone["done"]!.GetValue<int>(), undone["changed_since"]!.GetValue<int>(), undone["gone"]!.GetValue<int>()).ShouldBe((3, 1, 1));
        undone["note"]!.GetValue<string>().ShouldContain("changed by somebody since");
        mailbox.FolderOf(ids[1]).ShouldBe("f-junk");
        new[] { ids[0], ids[3], ids[4] }.ShouldAllBe(id => mailbox.FolderOf(id) == "f-inbox");

        // An undo is undone too, and as exactly.
        await server.RunAsync(undone["undo"]!.GetValue<string>());
        (mailbox.FolderOf(ids[0]), mailbox.FolderOf(ids[1])).ShouldBe(("f-archive", "f-junk"));
    }

    [Fact]
    public async Task AFolderThatIsGone_LeavesThemWhereTheyAre()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var folder = mailbox.AddFolder("Proyecto");
        var id = mailbox.Receive("acta", _noon, folder: folder);
        await server.CopyAsync();
        var did = await server.RunAsync("""./move --to Archivo --where "folder = 'Proyecto'" """);
        mailbox.RemoveFolder(folder);

        var undone = await server.RunAsync(did["undo"]!.GetValue<string>());

        (undone["done"]!.GetValue<int>(), undone["folder_gone"]!.GetValue<int>()).ShouldBe((0, 1));
        undone["undo"].ShouldBeNull();
        mailbox.FolderOf(id).ShouldBe("f-archive");
    }

    // One that takes long is answered while it goes on, and stopped to be undone.
    [Fact]
    public async Task ALongOne_AnswersHowFarItGot_AndGoesOn()
    {
        var (server, mailbox) = await StartAsync(filing => filing with { AtOnce = 20, AnswerWithin = TimeSpan.FromMilliseconds(300) });
        await using var _ = server;
        var ids = Enumerable.Range(0, 100).Select(i => mailbox.Receive($"recibo {i}", _noon.AddMinutes(-i))).ToList();
        await server.CopyAsync();
        var held = new TaskCompletionSource();
        mailbox.OnMoved = moved =>
        {
            if (moved == 21)
            {
                server.Graph.HoldingAnswers = held.Task;
            }
        };

        var begun = await server.RunAsync("./move --to Archivo --where true");

        // Those being asked for just now are to be done yet, as any after them.
        (begun["state"]!.GetValue<string>(), begun["done"]!.GetValue<int>(), begun["to_go"]!.GetValue<int>()).ShouldBe(("going on", 20, 80));
        begun["unsure"].ShouldBeNull();
        var file = $"/outlook/operations/{begun["operation"]}.json";
        begun["note"]!.GetValue<string>().ShouldContain($"/mail{file}");
        held.SetResult();
        await Eventually.Until(async () => JsonNode.Parse(await server.TextAsync(file))!["state"]!.GetValue<string>() == "ended", "its end");
        var ended = JsonNode.Parse(await server.TextAsync(file))!;
        ended["done"]!.GetValue<int>().ShouldBe(100);
        var changes = ended["changes"]!.AsArray();
        changes.Count.ShouldBe(100);
        (changes[0]!["from"]!.GetValue<string>(), changes[0]!["to"]!.GetValue<string>(), changes[0]!["state"]!.GetValue<string>())
            .ShouldBe(("Bandeja de entrada", "Archivo", "done"));
        ids.ShouldAllBe(id => mailbox.FolderOf(id) == "f-archive");
    }

    [Fact]
    public async Task OneThatGoesOn_IsStoppedToBeUndone()
    {
        var (server, mailbox) = await StartAsync(filing => filing with { AtOnce = 20, AnswerWithin = TimeSpan.FromMilliseconds(300) });
        await using var _ = server;
        var ids = Enumerable.Range(0, 100).Select(i => mailbox.Receive($"recibo {i}", _noon.AddMinutes(-i))).ToList();
        await server.CopyAsync();
        var held = new TaskCompletionSource();
        mailbox.OnMoved = moved =>
        {
            if (moved == 21)
            {
                server.Graph.HoldingAnswers = held.Task;
            }
        };
        var begun = await server.RunAsync("./move --to Archivo --where true");
        mailbox.OnMoved = null;

        var undoing = server.RunAsync(begun["undo"]!.GetValue<string>());
        await Task.Delay(100);
        held.SetResult();
        var undone = await undoing;

        await Eventually.Until(() => ids.All(id => mailbox.FolderOf(id) == "f-inbox"), "all of them to be back");
        undone["what"]!.GetValue<string>().ShouldBe($"undo {begun["operation"]}");
        JsonNode.Parse(await server.TextAsync($"/outlook/operations/{begun["operation"]}.json"))!["note"]!.GetValue<string>().ShouldContain("It was stopped");
        mailbox.Moved.ShouldBeLessThan(200);
    }

    // After thousands of changes the mailbox takes a while to be read again, longer than a question waits. An undo waits.
    [Fact]
    public async Task UndoneWhileTheMailboxIsStillRead_ItWaitsForThat_ForAsLongAsAnAnswerMay()
    {
        await using var server = await MailServer.StartAsync(settings => settings with
        {
            Filing = settings.Filing with { AnswerWithin = TimeSpan.FromMilliseconds(500) },
            Upkeep = settings.Upkeep with { AnswerWithin = TimeSpan.FromMilliseconds(50) }
        });
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        var id = mailbox.Receive("Tu factura", _noon);
        await server.CopyAsync();
        var did = (await server.RunAsync("./move --to Archivo --where true"))["undo"]!.GetValue<string>();
        server.Clock.Advance(TimeSpan.FromMinutes(2));
        var held = new TaskCompletionSource();
        server.Graph.Holding = held.Task;
        await server.RowsAsync("select key from messages");

        var tooLong = await server.ExecAsync(did);
        (tooLong["exitCode"]!.GetValue<int>(), tooLong["stderr"]!.GetValue<string>().Contains("try again")).ShouldBe((1, true));
        mailbox.FolderOf(id).ShouldBe("f-archive");

        var undoing = server.RunAsync(did);
        await Task.Delay(100);
        held.SetResult();
        (await undoing)["done"]!.GetValue<int>().ShouldBe(1);
        mailbox.FolderOf(id).ShouldBe("f-inbox");
    }

    // A reading on its way when the undo is asked for, and already past the folder its person has just changed.
    [Fact]
    public async Task MovedWhileTheMailboxIsRead_ItStaysWhereItsPersonPutIt()
    {
        await using var server = await MailServer.StartAsync(settings => settings with
        {
            Upkeep = settings.Upkeep with { AnswerWithin = TimeSpan.FromMilliseconds(50) }
        });
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        var id = mailbox.Receive("Tu factura", _noon);
        await server.CopyAsync();
        var did = (await server.RunAsync("./move --to Archivo --where true"))["undo"]!.GetValue<string>();
        server.Clock.Advance(TimeSpan.FromMinutes(2));
        var (folders, messages) = (new TaskCompletionSource(), new TaskCompletionSource());
        server.Graph.HoldingAnswers = folders.Task;
        await server.RowsAsync("select key from messages");
        var batches = server.Graph.Batches.Count;
        server.Graph.HoldingAnswers = messages.Task;
        folders.SetResult();
        await Eventually.Until(() => server.Graph.Batches.Count > batches, "its folders to be read");
        mailbox.Move(id, "f-junk");

        var undoing = server.RunAsync(did);
        await Task.Delay(100);
        messages.SetResult();

        (await undoing)["changed_since"]!.GetValue<int>().ShouldBe(1);
        mailbox.FolderOf(id).ShouldBe("f-junk");
    }

    [Fact]
    public async Task WhereOutlookFailsEveryChange_ItGivesUp_AndSaysSo()
    {
        var (server, mailbox) = await StartAsync(filing => filing with { Tries = 1 });
        await using var _ = server;
        var id = mailbox.Receive("Tu factura", _noon);
        await server.CopyAsync();
        server.Graph.FailingChanges = HttpStatusCode.InternalServerError;

        var ran = await server.ExecAsync("./move --to Archivo --where true");

        ran["exitCode"]!.GetValue<int>().ShouldBe(1);
        var stopped = JsonNode.Parse(ran["stdout"]!.GetValue<string>())!;
        (stopped["state"]!.GetValue<string>(), stopped["done"]!.GetValue<int>()).ShouldBe(("stopped", 0));
        stopped["note"]!.GetValue<string>().ShouldContain("could not be reached");
        server.Graph.Asked.Count(address => address.EndsWith("/move", StringComparison.Ordinal)).ShouldBe(1);
        mailbox.FolderOf(id).ShouldBe("f-inbox");
    }

    // It answers which messages, and nothing else comes of it: no file of the server's, no other mailbox.
    [Theory]
    [InlineData("exists (select 1 from read_text('/etc/passwd'))")]
    [InlineData("nothing_like_it = 1")]
    [InlineData("true; drop table messages")]
    public async Task ACondition_IsTrustedWithNoMoreThanAQuery(string condition)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var id = mailbox.Receive("Tu factura", _noon);
        await server.CopyAsync();

        var refused = await server.ExecAsync($"./move --to Archivo --where \"{condition}\"");

        refused["exitCode"]!.GetValue<int>().ShouldBe(2);
        refused["stderr"]!.GetValue<string>().ShouldContain("could not be answered");
        mailbox.FolderOf(id).ShouldBe("f-inbox");
    }

    [Fact]
    public async Task AConditionThatClosesWhatItIsIn_ReachesNoOtherMailbox()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var other = server.Links.Link(MailServer.Ana, "ana.work@outlook.example").Mailbox;
        var mine = mailbox.Receive("mine", _noon);
        var there = other.Receive("there", _noon);
        await server.CopyAsync();
        var theirs = (await server.RowsAsync("select key from messages where mailbox <> 'outlook'")).Single();

        await server.ExecAsync($"""./move --to Archivo --where "false) union all select '{theirs}' as key where (true" """);
        await server.ExecAsync("""./move --to Archivo --where "false) union all by name select key, received from messages where (true" """);
        await server.RunAsync("""./move --to Archivo --where "true -- all of them" """);

        mailbox.FolderOf(mine).ShouldBe("f-archive");
        other.FolderOf(there).ShouldBe("f-inbox");
        (await server.ExecAsync($"./move --to Archivo {theirs}"))["stderr"]!.GetValue<string>().ShouldContain("Not in the mailbox");
        (await server.ExecAsync($"./move --to Archivo '/mail{(await server.DirectoryAsync("there"))}'"))["exitCode"]!.GetValue<int>().ShouldBe(2);
    }

    [Theory]
    [InlineData("./move --to Archivo", "Name the messages")]
    [InlineData("./move --to Archivo --where true ~k3f9x", "not both")]
    [InlineData("./move --where true", "Say where with --to")]
    [InlineData("./move --to Facturas --where true", "The folders are: Bandeja de entrada, ")]
    [InlineData("./move --to Archivo --all", "takes no --all")]
    [InlineData("./move --to", "--to needs a value")]
    [InlineData("./move --to Archivo ~k3f9x", "Not in the mailbox: ~k3f9x")]
    [InlineData("./move --to Archivo factura", "a key is as ~k3f9")]
    [InlineData("./mark --where true", "one mark")]
    [InlineData("./mark --read --flag --where true", "one mark")]
    [InlineData("./undo", "./undo <operation>")]
    [InlineData("./undo o3f9x", "There is no operation o3f9x")]
    [InlineData("./move --to Archivo --where true && ./mark --read", "Run one action per call")]
    public async Task ARunThatCannotBeRead_ChangesNothing_AndSaysWhy(string command, string says)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var id = mailbox.Receive("Tu factura", _noon);
        await server.CopyAsync();

        var refused = await server.ExecAsync(command);

        refused["exitCode"]!.GetValue<int>().ShouldBe(2);
        refused["stderr"]!.GetValue<string>().ShouldContain(says);
        mailbox.FolderOf(id).ShouldBe("f-inbox");
    }

    [Fact]
    public async Task TheActions_AreListed_AndRunFromTheirMailboxAlone()
    {
        var (server, _) = await StartAsync();
        await using var __ = server;
        await server.CopyAsync();

        var listed = await server.GlobAsync("/outlook", "*");
        listed["executables"]!.AsArray().Select(one => one!.GetValue<string>()).ShouldBe(["/outlook/move", "/outlook/mark", "/outlook/new_folder", "/outlook/undo"]);
        (await server.InfoAsync("/outlook/move"))["executable"]!.GetValue<bool>().ShouldBeTrue();
        (await server.ReadAsync("/outlook/move"))["message"]!.GetValue<string>().ShouldContain("executable-only");
        (await server.ExecAsync("./move --help", "/outlook/move"))["stdout"]!.GetValue<string>().ShouldContain("--dry-run");
        (await server.ExecAsync("./sort"))["stderr"]!.GetValue<string>().ShouldBe("command not found: sort\navailable: move, mark, new_folder, undo");
        var root = await server.ExecAsync("./move --help", "/");
        (root["exitCode"]!.GetValue<int>(), root["stderr"]!.GetValue<string>().Contains("/mail/outlook")).ShouldBe((127, true));
    }

    [Fact]
    public async Task WhatWasDone_IsListedNewestFirst_ForThirtyDays()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        mailbox.Receive("Tu factura", _noon);
        await server.CopyAsync();
        var first = await server.RunAsync("./mark --read --where true");
        server.Clock.Advance(TimeSpan.FromDays(29));
        var second = await server.RunAsync("./mark --flag --where true");

        (await server.ListAsync("/outlook/operations", "*"))
            .ShouldBe([$"/outlook/operations/{second["operation"]}.json", $"/outlook/operations/{first["operation"]}.json"]);
        (await server.ReadAsync($"/outlook/operations/{first["operation"]}.json"))["content"]!.GetValue<string>()
            .ShouldContain("\"marked\":\"read\"");

        server.Clock.Advance(TimeSpan.FromDays(2));
        await server.CopyAsync();

        (await server.ListAsync("/outlook/operations", "*")).ShouldBe([$"/outlook/operations/{second["operation"]}.json"]);
    }

    [Fact]
    public async Task AScheduledTurn_FilesAsItsPersonDoes_AndNobodyElse()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var id = mailbox.Receive("Tu factura", _noon);
        await server.CopyAsync();
        var fire = new ConversationContext(
            "jonas", "sched-x", "scheduler", new ReplyTarget("scheduling", "sched-x"), OriginKind: MessageOriginKind.Schedule,
            Principal: new Principal("scheduling", MailServer.Ana.UserId, MailServer.Ana));

        var ran = await server.CallAsync(
            "fs_exec", new() { ["path"] = "/outlook", ["command"] = "./move --to Archivo --where true" }, fire);

        ran["exitCode"]!.GetValue<int>().ShouldBe(0);
        mailbox.FolderOf(id).ShouldBe("f-archive");
        var operation = JsonNode.Parse(ran["stdout"]!.GetValue<string>())!["operation"]!.GetValue<string>();

        // Bruno has a mailbox of the same name, and nothing of hers.
        server.Links.Link(MailServer.Bruno, "bruno@outlook.example");
        await server.CopyAsync();
        (await server.ExecAsync($"./undo {operation}", person: MailServer.Bruno))["stderr"]!.GetValue<string>().ShouldContain("There is no operation");
        (await server.InfoAsync($"/outlook/operations/{operation}.json", MailServer.Bruno))["exists"]!.GetValue<bool>().ShouldBeFalse();
        (await server.CallAsync("fs_exec", new() { ["path"] = "/outlook", ["command"] = $"./undo {operation}" }, turn: null))["errorCode"]!
            .GetValue<string>().ShouldBe("permission_denied");
        mailbox.FolderOf(id).ShouldBe("f-archive");
    }

    // Changed and read back while its folders are read again, a change is never lost to a page from before it.
    [Fact]
    public async Task ReadAfterAChange_TheMailboxIsAsItWasMade()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        mailbox.Receive("Tu factura", _noon);
        await server.CopyAsync();
        var key = (await server.DirectoryAsync("factura")).Split(' ')[^1];

        await server.RunAsync($"./move --to Archivo {key}");
        server.Clock.Advance(TimeSpan.FromMinutes(2));

        (await server.RowsAsync("select folder, key from messages")).ShouldBe([$"Archivo | {key}"]);
    }

    // What a built app's check asks is judged on the mailbox as it is, and made nowhere.
    [Fact]
    public async Task AskedOfAMock_NothingChanges()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var id = mailbox.Receive("Tu factura", _noon);
        await server.CopyAsync();
        var directory = await server.DirectoryAsync("factura");
        var hers = server.Service<MailFileSystem>().For(new FileSystemCaller(MailServer.TurnOf(MailServer.Ana), Bridge: null));
        var mocked = new WriteMock([new FileSystemMount("mail", "/mail", "d")], maxFileBytes: 1_000_000)
            .Over(new FileSystemResolution(new InProcessMount(hers), "", "/mail")).Backend;

        var ran = await mocked.ExecAsync("/outlook", "./move --to Archivo --where true", null, CancellationToken.None);
        var moved = await mocked.MoveAsync(directory, $"{Folders}/Archivo/{directory.Split('/')[^1]}", false, true, CancellationToken.None);
        var removed = await mocked.DeleteAsync(directory, CancellationToken.None);

        (ran.TryGetValue(out var _, out var _), moved.TryGetValue(out var _, out var _), removed.TryGetValue(out var _, out var _))
            .ShouldBe((true, true, true));
        mailbox.FolderOf(id).ShouldBe("f-inbox");
        (await server.ListAsync("/outlook/operations", "*")).ShouldBeEmpty();
    }

    [Fact]
    public async Task NothingOfIt_IsLogged()
    {
        var (server, mailbox) = await StartAsync(filing => filing with { Tries = 0 });
        await using var _ = server;
        mailbox.AddFolder("Divorcio");
        mailbox.Receive("asunto secreto", _noon);
        await server.CopyAsync();
        server.Graph.LosingAnswers = 1;

        await server.ExecAsync("""./move --to Divorcio --where "subject like '%secreto%'" """);

        var logged = string.Join("\n", server.Logs.Messages);
        logged.ShouldContain("operation on mailbox");
        logged.ShouldNotContain("Divorcio");
        logged.ShouldNotContain("secreto");
    }
}