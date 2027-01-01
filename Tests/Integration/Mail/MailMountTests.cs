using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.Tools;
using Infrastructure.Agents;
using McpServerMail.Store;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Mail;

// /mail as the agent's tools reach it: the shipped server over MCP, against a stand-in for Outlook.
public class MailMountTests
{
    private static readonly DateTimeOffset _noon = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ALinkedMailbox_IsListedAsItsFoldersAndMessages()
    {
        await using var server = await MailServer.StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        var bills = mailbox.AddFolder("Facturas", "f-inbox");
        mailbox.Receive("Tu factura de diciembre", _noon);
        mailbox.Receive("Tu factura de noviembre", _noon.AddDays(-30), folder: bills);
        mailbox.Receive("Nos vemos", _noon, from: "Ana <ana@outlook.example>", to: "Bruno <bruno@example.org>", folder: "f-sent");
        await server.CopyAsync();

        (await server.ListAsync("/", "*")).ShouldBe(["/README.md", "/outlook/"]);
        (await server.ListAsync("/outlook", "*")).ShouldBe(
        [
            "/outlook/messages.parquet", "/outlook/drafts/", "/outlook/operations/", "/outlook/folders/", "/outlook/rules/", "/outlook/contacts/", "/outlook/move", "/outlook/mark", "/outlook/new_folder", "/outlook/undo"
        ]);
        (await server.ListAsync("/outlook/folders", "*")).ShouldBe(
        [
            "/outlook/folders/Bandeja de entrada/", "/outlook/folders/Borradores/", "/outlook/folders/Elementos enviados/",
            "/outlook/folders/Archivo/", "/outlook/folders/Correo no deseado/", "/outlook/folders/Elementos eliminados/"
        ]);
        var inbox = await server.ListAsync("/outlook/folders/Bandeja de entrada", "*");
        inbox.Count.ShouldBe(2);
        inbox[0].ShouldBe("/outlook/folders/Bandeja de entrada/Facturas/");
        inbox[1].ShouldMatch("^/outlook/folders/Bandeja de entrada/2026-12-31T1300 Iberdrola - Tu factura de diciembre ~k[0-9a-z]+/$");
        (await server.ListAsync("/outlook/folders/Elementos enviados", "*")).ShouldHaveSingleItem()
            .ShouldContain("/2026-12-31T1300 To Bruno <bruno@example.org> - Nos vemos ~k");
        (await server.ListAsync("/", "**/*noviembre*")).ShouldHaveSingleItem().ShouldContain("/Facturas/2026-12-01T1300 ");
    }

    // Whatever words stand before it, in any case, and in a folder asked in another case.
    [Fact]
    public async Task AKey_OpensItsMessage_WhateverWordsStandBeforeIt()
    {
        await using var server = await MailServer.StartAsync();
        server.Links.Link(MailServer.Ana).Mailbox.Receive("Tu factura", _noon);
        await server.CopyAsync();
        var path = (await server.ListAsync("/outlook/folders/Bandeja de entrada", "*")).Single();
        var key = path.TrimEnd('/').Split(' ')[^1];

        foreach (var said in new[] { path, $"/outlook/folders/bandeja de entrada/{key}", $"/outlook/folders/Bandeja de entrada/anything {key.ToUpperInvariant()}" })
        {
            var info = await server.InfoAsync(said);
            info["exists"]!.GetValue<bool>().ShouldBeTrue(said);
            info["isDirectory"]!.GetValue<bool>().ShouldBeTrue();
        }

        (await server.InfoAsync("/outlook/folders/Bandeja de entrada/~kzzz"))["exists"]!.GetValue<bool>().ShouldBeFalse();
    }

    // The key outlives a move, and a folder it is asked in that never held it says where it is all the same.
    [Fact]
    public async Task InAFolderItIsNotIn_AMessagesKeyNamesWhereItIs()
    {
        await using var server = await MailServer.StartAsync();
        server.Links.Link(MailServer.Ana).Mailbox.Receive("Tu factura", _noon);
        await server.CopyAsync();
        var path = (await server.ListAsync("/outlook/folders/Bandeja de entrada", "*")).Single().TrimEnd('/');

        var info = await server.InfoAsync($"/outlook/folders/Archivo/{path.Split('/')[^1]}");

        info["errorCode"]!.GetValue<string>().ShouldBe("not_found");
        info["hint"]!.GetValue<string>().ShouldContain($"is now at /mail{path}.");
    }

    [Fact]
    public async Task AFolderNamedLikeAPath_OrLikeAMessage_IsToldApartAndReached()
    {
        await using var server = await MailServer.StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        mailbox.Receive("under a slash", _noon, folder: mailbox.AddFolder("I/O"));
        mailbox.Receive("under a key", _noon, folder: mailbox.AddFolder("2026-12-31T1300 Iberdrola - Tu factura ~k1"));
        await server.CopyAsync();

        var folders = (await server.ListAsync("/outlook/folders", "*")).Skip(6).ToList();

        folders.ShouldBe(
        [
            "/outlook/folders/2026-12-31T1300 Iberdrola - Tu factura %7Ek1/", "/outlook/folders/I%2FO/"
        ]);
        (await server.ListAsync(folders[0], "*")).ShouldHaveSingleItem().ShouldContain("under a key");
        (await server.ListAsync(folders[1], "*")).ShouldHaveSingleItem().ShouldContain("under a slash");
    }

    // An empty answer would read as an empty mailbox.
    [Fact]
    public async Task ForNobody_AndForAPersonWithNoMailbox_ItSaysWhy()
    {
        await using var server = await MailServer.StartAsync();
        server.Links.Link(MailServer.Bruno);
        await server.CopyAsync();
        var asks = new (string Tool, Dictionary<string, object?> Arguments)[]
        {
            ("fs_glob", new() { ["basePath"] = "/", ["pattern"] = "*" }),
            ("fs_query", new() { ["path"] = "/", ["sql"] = "select 1" }),
            ("fs_info", new() { ["path"] = "/outlook" }),
            ("fs_read", new() { ["path"] = "/outlook/messages.parquet" }),
            ("fs_blob_read", new() { ["path"] = "/outlook/messages.parquet" })
        };
        var guest = new ConversationContext(
            "jonas", "conversation-1", "guest", new ReplyTarget("voice", "kitchen"), Principal: new Principal("voice", "guest", null));

        foreach (var (tool, arguments) in asks)
        {
            (await server.CallAsync(tool, arguments, turn: null))["errorCode"]!.GetValue<string>().ShouldBe("permission_denied", tool);
            (await server.CallAsync(tool, arguments, guest))["errorCode"]!.GetValue<string>().ShouldBe("permission_denied", tool);
            var none = await server.CallAsync(tool, arguments, MailServer.TurnOf(MailServer.Ana));
            none["errorCode"]!.GetValue<string>().ShouldBe("authentication", tool);
            none["hint"]!.GetValue<string>().ShouldContain("account page");
        }

        // What the mount is, a person with none linked can still read.
        (await server.CallAsync("fs_read", new() { ["path"] = "/README.md" }, MailServer.TurnOf(MailServer.Ana)))["content"]!
            .GetValue<string>().ShouldContain("## `messages`");
    }

    [Fact]
    public async Task OnePersonsCall_ReachesNobodyElsesMail()
    {
        await using var server = await MailServer.StartAsync();
        server.Links.Link(MailServer.Ana).Mailbox.Receive("ana's", _noon);
        server.Links.Link(MailServer.Bruno, "bruno@outlook.example").Mailbox.Receive("bruno's", _noon);
        server.Links.Link(MailServer.Neighbour, "neighbour@outlook.example").Mailbox.Receive("the neighbour's", _noon);
        await server.CopyAsync();

        foreach (var (person, own) in new[]
                 {
                     (MailServer.Ana, "ana's"), (MailServer.Bruno, "bruno's"), (MailServer.Neighbour, "the neighbour's")
                 })
        {
            (await server.RowsAsync("select subject from messages", person)).ShouldBe([own]);
            (await server.RowsAsync("select sum(messages) from folders", person)).ShouldBe(["1"]);
            (await server.ListAsync("/", "**/*~k*", person)).ShouldHaveSingleItem().ShouldContain(own);
        }

        // The same person's id in another household is somebody else.
        (await server.InfoAsync("/outlook", new Account("household-next-door", MailServer.Ana.UserId)))["errorCode"]!
            .GetValue<string>().ShouldBe("authentication");
    }

    [Fact]
    public async Task APersonsSecondMailbox_IsADirectoryBesideTheFirst_AndQueriedWithIt()
    {
        await using var server = await MailServer.StartAsync();
        server.Links.Link(MailServer.Ana).Mailbox.Receive("to the first", _noon);
        var second = server.Links.Link(MailServer.Ana, "Ana.Work+x@outlook.example");
        second.Mailbox.Receive("to the second", _noon);
        await server.CopyAsync();

        (await server.ListAsync("/", "*/")).ShouldBe(["/outlook/", "/outlook-ana.workx/"]);
        (await server.RowsAsync("select mailbox, subject from messages order by mailbox"))
            .ShouldBe(["outlook | to the first", "outlook-ana.workx | to the second"]);
    }

    [Fact]
    public async Task Unlinked_AMailboxsIndexIsRemoved()
    {
        await using var server = await MailServer.StartAsync();
        var (link, mailbox) = server.Links.Link(MailServer.Ana);
        mailbox.Receive("Tu factura", _noon);
        server.Links.Link(MailServer.Bruno).Mailbox.Receive("bruno's", _noon);
        await server.CopyAsync();
        (await server.KeptAsync()).ShouldBe((2, 12, 2));

        server.Links.Unlink(link);
        (await server.GlobAsync("/", "*"))["errorCode"]!.GetValue<string>().ShouldBe("authentication");

        (await server.KeptAsync()).ShouldBe((1, 6, 1));
    }

    // An old conversation still holds keys of the mailbox as it was first linked.
    [Fact]
    public async Task LinkedAgain_NoKeyItHadNamesAnotherMessage()
    {
        await using var server = await MailServer.StartAsync();
        var (link, mailbox) = server.Links.Link(MailServer.Ana);
        mailbox.Receive("before", _noon);
        await server.CopyAsync();
        var key = (await server.RowsAsync("select key from messages")).Single();

        server.Links.Unlink(link);
        server.Links.Link(MailServer.Ana).Mailbox.Receive("after", _noon);
        await server.CopyAsync();

        (await server.RowsAsync("select subject from messages")).ShouldBe(["after"]);
        (await server.InfoAsync($"/outlook/folders/Bandeja de entrada/{key}"))["exists"]!.GetValue<bool>().ShouldBeFalse();
    }

    // A computer's clock is set back now and then, by itself.
    [Fact]
    public async Task WithTheClockSetBack_WhatWasLinkedAndWhatCameSince_IsReadAllTheSame()
    {
        await using var server = await MailServer.StartAsync();
        var (link, mailbox) = server.Links.Link(MailServer.Ana);
        mailbox.Receive("before", _noon);
        await server.CopyAsync();

        server.Clock.Advance(TimeSpan.FromMinutes(-30));
        mailbox.Receive("since", _noon);
        (await server.RowsAsync("select subject from messages order by subject")).ShouldBe(["before", "since"]);

        server.Links.Unlink(link);
        server.Links.Link(MailServer.Ana).Mailbox.Receive("after", _noon);
        await server.CopyAsync();
        (await server.RowsAsync("select subject from messages")).ShouldBe(["after"]);
    }

    // Nothing runs for somebody disabled, and their mail is there when they are back.
    [Fact]
    public async Task ForSomebodyStopped_NothingIsAskedOfOutlook_AndNothingIsForgotten()
    {
        await using var server = await MailServer.StartAsync();
        var (link, mailbox) = server.Links.Link(MailServer.Ana);
        mailbox.Receive("Tu factura", _noon);
        await server.CopyAsync();
        server.Links.Change(link with { Stopped = true });
        var asked = server.Graph.Asked.Count;

        await server.CopyAsync();

        server.Graph.Asked.Count.ShouldBe(asked);
        (await server.KeptAsync()).Messages.ShouldBe(1);
    }

    // The README's own statements answer, and each column it explains is there.
    [Fact]
    public async Task EveryStatementTheReadmeStartsFrom_Answers()
    {
        await using var server = await MailServer.StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        mailbox.Receive("one", DateTimeOffset.UtcNow.AddHours(-2));
        mailbox.Receive("two", DateTimeOffset.UtcNow.AddHours(-1), read: true);
        mailbox.Receive("other", DateTimeOffset.UtcNow, from: "news@shop.example", folder: "f-junk");
        mailbox.AddContact(new JsonObject { ["displayName"] = "Ana García", ["mobilePhone"] = "+34 600" });
        await server.CopyAsync();
        var readme = (await server.CallAsync("fs_read", new() { ["path"] = "/README.md" }, MailServer.TurnOf(MailServer.Ana)))["content"]!
            .GetValue<string>();
        // As the numbered read hands it over: each line with its number before it.
        var text = string.Join('\n', readme.Split('\n').Select(line => line[(line.IndexOf(": ", StringComparison.Ordinal) + 2)..]));

        var statements = text.Split("```sql").Skip(1).Select(part => part.Split("```")[0]).ToList();

        statements.Count.ShouldBe(4);
        (await server.RowsAsync(statements[0])).ShouldBe(["iberdrola.example | 2 | 1"]);
        (await server.RowsAsync(statements[1])).ShouldBeEmpty();
        (await server.RowsAsync(statements[2])).ShouldHaveSingleItem().ShouldStartWith("Ana García |  | +34 600 |");
        var unread = await server.RowsAsync(statements[3]);
        unread.Count.ShouldBe(2);
        unread[0].ShouldContain("| other | /mail/outlook/folders/Correo no deseado/");
        unread[1].ShouldContain("| one | /mail/outlook/folders/Bandeja de entrada/");
    }

    // The index's own answer, whatever a caller of it has already checked.
    [Fact]
    public async Task TheIndex_AnswersAnotherPersonsMailbox_AsOneThatIsNotThere()
    {
        await using var server = await MailServer.StartAsync();
        var (link, mailbox) = server.Links.Link(MailServer.Ana);
        mailbox.Receive("Tu factura", _noon);
        await server.CopyAsync();
        var index = server.Service<IMailIndex>();
        var folders = (await index.FoldersAsync(MailServer.Ana, link.Id, CancellationToken.None)).Select(f => f.Id).ToList();
        var number = (await index.MessagesAsync(MailServer.Ana, link.Id, folders, CancellationToken.None)).ShouldHaveSingleItem().Number;

        foreach (var other in new[] { MailServer.Bruno, MailServer.Neighbour, MailServer.Ana with { TenantId = MailServer.Neighbour.TenantId } })
        {
            (await index.MailboxesAsync(other, CancellationToken.None)).ShouldBeEmpty();
            (await index.FoldersAsync(other, link.Id, CancellationToken.None)).ShouldBeEmpty();
            (await index.MessagesAsync(other, link.Id, folders, CancellationToken.None)).ShouldBeEmpty();
            (await index.MessageAsync(other, link.Id, number, CancellationToken.None)).ShouldBeNull();
            // And with no mailbox named at all, as a query that forgot to would ask.
            await using var db = server.Service<MailStore>().For(other);
            (await db.Folders.AnyAsync(), await db.Messages.AnyAsync()).ShouldBe((false, false));
        }
    }

    // What an agent's session makes of the mount: every file tool of its knows a call there is the person's alone, which
    // keeps the paths and statements of a failure out of the metrics.
    [Fact]
    public async Task InAnAgentsSession_EveryFileToolsCallHere_IsPersonal()
    {
        await using var server = await MailServer.StartAsync();
        await using var session = await ThreadSession.CreateAsync(
            [McpServerEndpoint.Configured(server.Endpoint, McpTestSecret.Value)], "jonas", "user-ana", "", [],
            new HashSet<string> { "read", "glob", "query", "info" }, null, CancellationToken.None);

        var here = new Dictionary<string, object?> { ["path"] = "/mail/outlook" };
        var elsewhere = new Dictionary<string, object?> { ["path"] = "/vault" };
        session.Tools.OfType<AIFunction>().Select(tool => tool.Name).ShouldContain("domain__filesystem__query");
        session.Tools.OfType<AIFunction>().ShouldAllBe(tool => PersonalCalls.Of(tool, here) && !PersonalCalls.Of(tool, elsewhere));
    }

    // A deployment's log is read by whoever runs it, who is not whose mail this is.
    [Fact]
    public async Task NoLogLine_HoldsAnythingOfTheMail_OrOfWhatWasAsked()
    {
        await using var server = await MailServer.StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        var folder = mailbox.AddFolder("Hush-folder");
        mailbox.Receive("Hush-subject", _noon, from: "Hush-name <hush@sender.example>", folder: folder);
        await server.CopyAsync();

        await server.QueryAsync("select 'hush-statement' from messages where subject like '%hush%'");
        await server.QueryAsync("select hush_column from messages");
        await server.ListAsync("/outlook/folders/Hush-folder", "*");
        await server.InfoAsync("/outlook/folders/Hush-nowhere/~k1");
        await server.BytesAsync("/outlook/messages.parquet");
        server.Graph.Failing = (0, 5, System.Net.HttpStatusCode.BadGateway, null);
        var other = server.Links.Link(MailServer.Ana, "hush-second@outlook.example").Mailbox;
        other.Receive("Hush-other", _noon);
        await server.GlobAsync("/", "*");
        server.Links.Away = true;
        await server.CopyAsync();

        server.Logs.Messages.ShouldContain(line => line.Contains("could not be read"));
        server.Logs.Messages.ShouldAllBe(line => !line.Contains("hush", StringComparison.OrdinalIgnoreCase));
        server.Logs.Messages.ShouldAllBe(line => !line.Contains("outlook.example", StringComparison.OrdinalIgnoreCase));
        server.Logs.Messages.ShouldAllBe(line => !line.Contains("token-", StringComparison.Ordinal));
    }
}