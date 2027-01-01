using System.Net;
using System.Text.Json.Nodes;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Mail;

// A mailbox's folders made, renamed, nested and thrown away, each put back by its undo.
public class MailFoldersTests
{
    private const string Folders = "/outlook/folders";
    private const string Bills = $"{Folders}/Facturas";

    private static readonly DateTimeOffset _noon = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    // Facturas with 2025 in it and a message in each, beside Trabajo.
    private static async Task<(MailServer Server, GraphMailbox Mailbox)> StartAsync()
    {
        var server = await MailServer.StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        var bills = mailbox.AddFolder("Facturas");
        mailbox.Receive("recibo de hoy", _noon, folder: bills);
        mailbox.Receive("recibo viejo", _noon.AddYears(-1), folder: mailbox.AddFolder("2025", bills));
        mailbox.AddFolder("Trabajo");
        await server.CopyAsync();
        return (server, mailbox);
    }

    private static string UndoIn(JsonNode answer) => MailServer.UndoIn(answer);

    private static async Task<string> KeyAsync(MailServer server, string subject) => (await server.DirectoryAsync(subject)).Split(' ')[^1];

    [Fact]
    public async Task ANestedFolder_IsMadeInOneCall_AndGoesByUndo()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;

        var made = await server.MakeFolderAsync("Viajes/2026/Lisboa");

        mailbox.FolderPaths.ShouldBe(["Facturas", "Facturas/2025", "Trabajo", "Viajes", "Viajes/2026", "Viajes/2026/Lisboa"]);
        made["note"]!.GetValue<string>().ShouldStartWith($"It is at /mail{Folders}/Viajes/2026/Lisboa. Undo it with ./undo ");
        // Known here at once, and one more goes in it.
        (await server.ListAsync($"{Folders}/Viajes/2026", "*")).ShouldBe([$"{Folders}/Viajes/2026/Lisboa/"]);
        (await server.MakeFolderAsync("Viajes/2026/Oporto"))["status"]!.GetValue<string>().ShouldBe("created");
        mailbox.FolderPaths.ShouldContain("Viajes/2026/Oporto");
        await server.MoveManyAsync("Viajes/2026/Lisboa", "subject = 'recibo de hoy'");
        (await server.ListAsync($"{Folders}/Viajes/2026/Lisboa", "*")).Count.ShouldBe(1);
        // Read again whole, it is as it was here.
        server.Clock.Advance(TimeSpan.FromMinutes(2));
        (await server.ListAsync($"{Folders}/Viajes/2026/Lisboa", "*")).Count.ShouldBe(1);

        // One holds a message and another folder by now: what is empty goes, and what is not stays.
        var half = await server.RunAsync(UndoIn(made));
        (half["done"]!.GetValue<int>(), half["changed_since"]!.GetValue<int>()).ShouldBe((0, 3));

        var operations = await server.ListAsync("/outlook/operations", "*");
        await server.RunAsync($"./undo {string.Join(' ', operations.Skip(1).Select(file => file.Split('/')[^1]))}");
        mailbox.FolderPaths.Where(folder => !folder.StartsWith("Elementos eliminados/", StringComparison.Ordinal))
            .ShouldBe(["Facturas", "Facturas/2025", "Trabajo"]);
        (await server.DirectoryAsync("recibo de hoy")).ShouldStartWith($"{Bills}/");
    }

    [Theory]
    [InlineData("Recibos", "Recibos", "Recibos/2025")]
    [InlineData("Trabajo/Facturas", "Trabajo/Facturas", "Trabajo/Facturas/2025")]
    [InlineData("Trabajo/Recibos de casa", "Trabajo/Recibos de casa", "Trabajo/Recibos de casa/2025")]
    [InlineData("Bandeja de entrada/A%2FB", "Bandeja de entrada/A/B", "Bandeja de entrada/A/B/2025")]
    [InlineData("facturas", "facturas", "facturas/2025")]
    public async Task AFolderRenamedOrNested_KeepsAllItHolds_AndIsPutBack(string to, params string[] becomes)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var (today, old) = (await KeyAsync(server, "recibo de hoy"), await KeyAsync(server, "recibo viejo"));

        var moved = await server.MoveAsync(Bills, $"{Folders}/{to}");

        moved["status"]!.GetValue<string>().ShouldBe("ok", moved.ToJsonString());
        mailbox.FolderPaths.ShouldBe([.. becomes.Append("Trabajo").Order(StringComparer.Ordinal)]);
        foreach (var __ in Enumerable.Range(0, 2))
        {
            (await server.InfoAsync($"{Folders}/{to}/{today}"))["exists"]!.GetValue<bool>().ShouldBeTrue();
            (await server.InfoAsync($"{Folders}/{to}/2025/{old}"))["exists"]!.GetValue<bool>().ShouldBeTrue();
            // And once the mailbox is read again.
            server.Clock.Advance(TimeSpan.FromMinutes(2));
        }

        await server.RunAsync(UndoIn(moved));

        mailbox.FolderPaths.ShouldBe(["Facturas", "Facturas/2025", "Trabajo"]);
        (await server.InfoAsync($"{Bills}/2025/{old}"))["exists"]!.GetValue<bool>().ShouldBeTrue();
    }

    // Thrown away twice under one name, as a folder made anew is.
    [Fact]
    public async Task AFolderRemoved_IsAmongTheDeleted_WithAllItHolds_AndComesBackWhole()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var old = await KeyAsync(server, "recibo viejo");

        var first = await server.RemoveAsync(Bills);
        mailbox.FolderPaths.ShouldBe(["Elementos eliminados/Facturas", "Elementos eliminados/Facturas/2025", "Trabajo"]);
        await server.MakeFolderAsync("Facturas");
        var second = await server.RemoveAsync(Bills);

        first["message"]!.GetValue<string>().ShouldBe("In Elementos eliminados, not deleted for good.");
        mailbox.FolderPaths.ShouldBe(
            ["Elementos eliminados/Facturas", "Elementos eliminados/Facturas (2)", "Elementos eliminados/Facturas/2025", "Trabajo"]);
        // What is among the deleted is left out of what a condition takes, however deep, and is there already.
        (await server.RunAsync("./mark --read --where true --dry-run"))["messages"]!.GetValue<int>().ShouldBe(0);
        (await server.RemoveAsync($"{Folders}/Elementos eliminados/Facturas"))["errorCode"]!.GetValue<string>().ShouldBe("invalid_argument");
        (await server.RemoveAsync(await server.DirectoryAsync("recibo viejo")))["errorCode"]!.GetValue<string>().ShouldBe("invalid_argument");

        await server.RunAsync(UndoIn(second));
        mailbox.FolderPaths.ShouldContain("Facturas");
        await server.RemoveAsync(Bills);
        await server.RunAsync(UndoIn(first));

        mailbox.FolderPaths.ShouldBe(["Elementos eliminados/Facturas (2)", "Facturas", "Facturas/2025", "Trabajo"]);
        (await server.InfoAsync($"{Bills}/2025/{old}"))["exists"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task TheMailboxsOwnFolders_StayAsTheyAre_WhateverTheyAreCalled()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        mailbox.AddFolder("Historial de conversaciones", wellKnownName: "conversationhistory");
        server.Clock.Advance(TimeSpan.FromMinutes(2));
        var asked = server.Graph.Asked.Count;

        foreach (var own in mailbox.Folders.Where(folder => folder.WellKnownName is not null).Select(folder => $"{Folders}/{folder.Name}"))
        {
            JsonNode[] refused =
            [
                await server.MoveAsync(own, $"{Folders}/Otra"), await server.MoveAsync(own, $"{Folders}/Trabajo/{own.Split('/')[^1]}"),
                await server.RemoveAsync(own)
            ];
            refused.ShouldAllBe(answer => answer["errorCode"]!.GetValue<string>() == "unsupported_operation");
            refused.ShouldAllBe(answer => answer["message"]!.GetValue<string>().Contains("own folders"));
        }

        server.Graph.Asked.Skip(asked).ShouldAllBe(address => !address.EndsWith("/move", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Trabajo", "already_exists", "move it to /mail/outlook/folders/Trabajo/Facturas")]
    [InlineData("trabajo", "already_exists", "with the pattern")]
    [InlineData("Facturas/2025/Facturas", "invalid_argument", "inside itself")]
    [InlineData("Facturas/Facturas", "invalid_argument", "inside itself")]
    [InlineData("Facturas", "invalid_argument", "there already")]
    [InlineData("Inbox/Facturas", "not_found", "this mailbox calls that one Bandeja de entrada")]
    [InlineData("%20", "invalid_argument", "more than spaces")]
    [InlineData("../../gmail/folders/Facturas", "invalid_argument", "its own mailbox")]
    public async Task AMoveThatCannotBe_SaysWhatToDo(string to, string code, string says)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;

        var refused = await server.MoveAsync(Bills, to.StartsWith("../../", StringComparison.Ordinal) ? $"/{to[6..]}" : $"{Folders}/{to}");

        refused["errorCode"]!.GetValue<string>().ShouldBe(code, refused.ToJsonString());
        $"{refused["message"]} {refused["hint"]}".ShouldContain(says);
        mailbox.FolderPaths.ShouldBe(["Facturas", "Facturas/2025", "Trabajo"]);
        (await server.ListAsync("/outlook/operations", "*")).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("folders/facturas/2025/", "already_exists", "/mail/outlook/folders/Facturas/2025")]
    [InlineData("folders/Facturas/ /", "invalid_argument", "more than spaces")]
    [InlineData("folders/deleted items/Viejo/", "not_found", "this mailbox calls that one Elementos eliminados")]
    [InlineData("folders/", "unsupported_operation", "/mail/<mailbox>/folders/")]
    [InlineData("Viajes/", "unsupported_operation", "/mail/<mailbox>/folders/")]
    [InlineData("drafts/Viajes/", "unsupported_operation", "draft.md")]
    public async Task AFolderThatCannotBeMade_SaysWhy(string path, string code, string says)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;

        var refused = await server.CallAsync("fs_make_directory", new() { ["path"] = $"/outlook/{path}" }, MailServer.TurnOf(MailServer.Ana));

        refused["errorCode"]!.GetValue<string>().ShouldBe(code, refused.ToJsonString());
        $"{refused["message"]} {refused["hint"]}".ShouldContain(says);
        mailbox.FolderPaths.Count.ShouldBe(3);
    }

    // A folder asked for that is not there is made on the way, by whatever files into it, and goes with the undo of that.
    [Theory]
    [InlineData("one")]
    [InlineData("many")]
    [InlineData("folder")]
    public async Task WhatIsFiledIntoAFolderThatIsNotThere_MakesIt_AndOneUndoPutsBackBoth(string what)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var message = await server.DirectoryAsync("recibo de hoy");

        var done = what switch
        {
            "one" => await server.MoveAsync(message, $"{Folders}/Viajes/2026/{message.Split('/')[^1]}"),
            "many" => await server.MoveManyAsync("Viajes/2026", "subject = 'recibo de hoy'"),
            _ => await server.MoveAsync(Bills, $"{Folders}/Viajes/2026/Facturas")
        };

        done["note"].ShouldNotBeNull(done.ToJsonString()).GetValue<string>().ShouldContain("The mail folder Viajes/2026 was made for it. Undo both with ./undo ");
        mailbox.FolderPaths.ShouldContain("Viajes/2026");
        (await server.DirectoryAsync("recibo de hoy")).ShouldStartWith($"{Folders}/Viajes/2026/");

        await server.RunAsync(UndoIn(done));

        mailbox.FolderPaths.Where(folder => !folder.StartsWith("Elementos eliminados/", StringComparison.Ordinal))
            .ShouldBe(["Facturas", "Facturas/2025", "Trabajo"]);
        (await server.DirectoryAsync("recibo de hoy")).ShouldBe(message);
    }

    [Fact]
    public async Task AskedToMakeNone_AMoveIntoAFolderThatIsNotThere_IsRefused()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var message = await server.DirectoryAsync("recibo de hoy");

        var refused = await server.CallAsync("fs_move", new()
        {
            ["sourcePath"] = message, ["destinationPath"] = $"{Folders}/Viajes/{message.Split('/')[^1]}", ["createDirectories"] = false
        }, MailServer.TurnOf(MailServer.Ana));

        refused["errorCode"]!.GetValue<string>().ShouldBe("not_found", refused.ToJsonString());
        $"{refused["message"]} {refused["hint"]}".ShouldContain("There is no mail folder Viajes. ");
        mailbox.FolderPaths.Count.ShouldBe(3);
    }

    // Made in Outlook since the mailbox was read here.
    [Fact]
    public async Task ANameTakenMeanwhile_IsSaid_AndNothingIsDoneTwice()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        mailbox.AddFolder("Recibos");

        var made = await server.MakeFolderAsync("Recibos/2027");
        var moved = await server.MoveAsync(Bills, $"{Folders}/Recibos");

        made["message"]!.GetValue<string>().ShouldContain("its name may be taken there by now");
        moved["message"]!.GetValue<string>().ShouldContain("may be taken there by now");
        mailbox.FolderPaths.ShouldBe(["Facturas", "Facturas/2025", "Recibos", "Trabajo"]);
    }

    [Fact]
    public async Task AnAnswerLostOnTheWay_IsLookedForInTheMailbox()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        server.Graph.LosingAnswers = 1;
        var made = await server.MakeFolderAsync("Viajes/2026");
        server.Graph.LosingAnswers = 1;
        var moved = await server.MoveAsync(Bills, $"{Folders}/Viajes/Facturas");

        made["status"]!.GetValue<string>().ShouldBe("created", made.ToJsonString());
        moved["status"]!.GetValue<string>().ShouldBe("ok", moved.ToJsonString());
        mailbox.FolderPaths.ShouldBe(["Trabajo", "Viajes", "Viajes/2026", "Viajes/Facturas", "Viajes/Facturas/2025"]);
    }

    [Fact]
    public async Task WithOutlookAway_NothingIsMade_AndItSaysSo()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        server.Graph.FailingChanges = HttpStatusCode.InternalServerError;

        var made = await server.MakeFolderAsync("Viajes");

        made["message"]!.GetValue<string>().ShouldContain("could not be reached");
        mailbox.FolderPaths.Count.ShouldBe(3);
    }

    // Renamed in Outlook between a move and its undo.
    [Fact]
    public async Task AFolderChangedSince_IsLeftAsItsPersonHasIt()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var moved = await server.MoveAsync(Bills, $"{Folders}/Recibos");
        mailbox.RenameFolder(mailbox.Folders.Single(folder => folder.Name == "Recibos").Id, "Mis recibos");

        var undone = await server.RunAsync(UndoIn(moved));

        (undone["done"]!.GetValue<int>(), undone["changed_since"]!.GetValue<int>()).ShouldBe((0, 1));
        mailbox.FolderPaths.ShouldContain("Mis recibos");
    }

    [Fact]
    public async Task ItsFile_SaysWhatWasDoneToEachFolder()
    {
        var (server, _) = await StartAsync();
        await using var __ = server;
        await server.MoveAsync(Bills, $"{Folders}/Trabajo/Recibos");
        await server.MakeFolderAsync("Facturas");

        var files = await server.ListAsync("/outlook/operations", "*");
        async Task<string> changesAsync(string file) => JsonNode.Parse(await server.TextAsync(file))!["changes"]!.ToJsonString();

        (await changesAsync(files[0])).ShouldBe("""[{"folder":"Facturas","made_in":"(the top)","state":"done"}]""");
        (await changesAsync(files[1])).ShouldBe(
            """
            [{"folder":"Trabajo/Recibos","named":"Facturas","renamed":"Recibos","state":"done"},{"folder":"Trabajo/Recibos","from":"(the top)","to":"Trabajo","state":"done"}]
            """);
    }

    [Fact]
    public async Task AFolder_IsNotMovedOffTheMailbox()
    {
        var (server, _) = await StartAsync();
        await using var __ = server;

        (await server.CallAsync("fs_move_out_check", new() { ["path"] = Bills }, MailServer.TurnOf(MailServer.Ana)))["hint"]!
            .GetValue<string>().ShouldContain("copy the messages");
    }
}