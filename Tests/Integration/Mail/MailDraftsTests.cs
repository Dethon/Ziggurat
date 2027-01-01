using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Mail;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Mail;

// Drafts written as files are, and what of them their person sees in Outlook.
public class MailDraftsTests
{
    private const string Drafts = "/outlook/drafts";
    private const string Jueves = $"{Drafts}/El jueves";
    private const string Hello = "---\nto: Ana García <ana@example.com>\ncc: luis@example.com\nsubject: El jueves\n---\n\nHola **Ana**:\n\n- uno\n- dos\n";

    private static readonly DateTimeOffset _noon = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    private static async Task<(MailServer Server, GraphMailbox Mailbox)> StartAsync()
    {
        var server = await MailServer.StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        mailbox.Receive("Cita", _noon, from: "Bruno <bruno@example.org>", to: "Ana <ana@outlook.example>, Eva <eva@example.com>",
            html: "<p>¿Te viene bien el jueves?</p>", files: [new GraphFile("plano.pdf", [1, 2, 3]), new GraphFile("notas.txt", "hola"u8.ToArray())]);
        await server.CopyAsync();
        return (server, mailbox);
    }

    private static Task<JsonNode> CreateAsync(MailServer server, string path, string content, bool overwrite = false) =>
        server.CallAsync("fs_create", new()
        {
            ["path"] = path, ["content"] = content, ["overwrite"] = overwrite, ["createDirectories"] = true
        }, MailServer.TurnOf(MailServer.Ana));

    private static Task<JsonNode> EditAsync(MailServer server, string path, string from, string to) =>
        server.CallAsync("fs_edit", new()
        {
            ["path"] = path, ["edits"] = new[] { new TextEdit(from, to) }
        }, MailServer.TurnOf(MailServer.Ana));

    private static Task<JsonNode> CopyAsync(MailServer server, string from, string to, bool overwrite = false) =>
        server.CallAsync("fs_copy", new()
        {
            ["sourcePath"] = from, ["destinationPath"] = to, ["overwrite"] = overwrite, ["createDirectories"] = true
        }, MailServer.TurnOf(MailServer.Ana));

    // As a file comes from another mount, a part at a time.
    private static async Task<JsonNode> PutAsync(MailServer server, string path, byte[] bytes, bool overwrite = false)
    {
        const int part = 4 * 1024 * 1024;
        JsonNode answer = new JsonObject();
        for (var offset = 0; offset == 0 || offset < bytes.Length; offset += part)
        {
            answer = await server.CallAsync("fs_blob_write", new()
            {
                ["path"] = path, ["contentBase64"] = Convert.ToBase64String(bytes.AsSpan(offset, Math.Min(part, bytes.Length - offset))),
                ["offset"] = offset, ["overwrite"] = overwrite, ["createDirectories"] = true, ["transfer"] = path.Length + "-" + bytes.Length, ["last"] = offset + part >= bytes.Length
            }, MailServer.TurnOf(MailServer.Ana));
            if (Code(answer) is not null)
            {
                return answer;
            }
        }

        return answer;
    }

    // Nobody may be there to answer what a send asks, which ends the turn: whatever it did is told by then.
    [Theory]
    [InlineData(MessageOriginKind.Schedule, true)]
    [InlineData(MessageOriginKind.Watch, true)]
    [InlineData(MessageOriginKind.Login, false)]
    public async Task ADraftOfATurnNobodyStarted_IsAnsweredWithTheReportFirst(MessageOriginKind origin, bool isReportFirst)
    {
        var (server, _) = await StartAsync();
        await using var __ = server;

        var made = await server.CallAsync("fs_create", new()
        {
            ["path"] = $"{Jueves}/draft.md", ["content"] = Hello, ["overwrite"] = false, ["createDirectories"] = true
        }, MailServer.TurnOf(MailServer.Ana) with { OriginKind = origin });

        made["note"]!.GetValue<string>().Contains("run its ./send last, with what this turn did written beside that call").ShouldBe(isReportFirst, made.ToJsonString());
    }

    [Fact]
    public async Task AFileWrittenIntoADraft_IsMade_AndThenWrittenOver()
    {
        var (server, _) = await StartAsync();
        await using var __ = server;
        await CreateAsync(server, $"{Jueves}/draft.md", Hello);

        (await CreateAsync(server, $"{Jueves}/attachments/nota.txt", "uno"))["status"]!.GetValue<string>().ShouldBe("created");
        (await CreateAsync(server, $"{Jueves}/attachments/nota.txt", "dos", overwrite: true))["status"]!.GetValue<string>().ShouldBe("overwritten");
    }

    // A model that misspelt it threw the draft away to write it again.
    [Fact]
    public async Task ADraftsName_StaysAsItIs_AndThatDoesNoHarm()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        await CreateAsync(server, $"{Jueves}/draft.md", Hello);

        var refused = await server.MoveAsync(Jueves, $"{Drafts}/viernes");

        (Code(refused), Said(refused).Contains("The name is seen here alone")).ShouldBe(("unsupported_operation", true));
        mailbox.Drafts.ShouldHaveSingleItem();
    }

    private static string? Code(JsonNode answer) => answer["errorCode"]?.GetValue<string>();

    private static string Said(JsonNode answer) => $"{answer["message"]} {answer["hint"]}";

    [Fact]
    public async Task AMessageOfItsOwn_IsADraftInOutlook_WithItsMarkdownDrawn()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        (await server.ListAsync("/outlook", "*")).ShouldContain($"{Drafts}/");
        (await server.ListAsync(Drafts, "*")).ShouldBeEmpty();

        var made = await CreateAsync(server, $"{Jueves}/draft.md", Hello);

        made["status"]?.GetValue<string>().ShouldBe("created", made.ToJsonString());
        made["note"]!.GetValue<string>().ShouldBe("It is to Ana García <ana@example.com>, luis@example.com, about 'El jueves'. It is among the drafts "
                                                  + "in Outlook too. Nothing was sent: run its ./send only if they told you to send it, and else say that it waits there.");
        var id = mailbox.Drafts.ShouldHaveSingleItem();
        var (to, cc, bcc, subject, html) = mailbox.Shown(id);
        (to, cc, bcc, subject).ShouldBe(("ana@example.com", "luis@example.com", "", "El jueves"));
        html.ShouldContain("<strong>Ana</strong>");
        html.ShouldContain("<li>uno</li>");
        (await server.TextAsync($"{Jueves}/draft.md")).ShouldBe(Hello);
        (await server.ListAsync(Jueves, "**/*")).ShouldBe([$"{Jueves}/attachments/", $"{Jueves}/draft.md", $"{Jueves}/send"], ignoreOrder: true);
        (await server.ListAsync("/outlook", "drafts/**/draft.md")).ShouldBe([$"{Jueves}/draft.md"]);
        (await server.ListAsync($"{Jueves}/attachments", "*")).ShouldBeEmpty();
        // Known here at once, and one row of the mailbox's like any other.
        (await server.RowsAsync("select subject, is_draft from messages where is_draft")).ShouldBe(["El jueves | true"]);
        // Read again from Outlook it is the same one.
        server.Clock.Advance(TimeSpan.FromMinutes(2));
        (await server.ListAsync(Drafts, "*")).ShouldBe([$"{Jueves}/"]);
        (await server.RowsAsync("select count(*) from messages where is_draft")).ShouldBe(["1"]);
    }

    [Theory]
    [InlineData("reply_to", "bruno@example.org")]
    [InlineData("reply_to_all", "bruno@example.org, eva@example.com")]
    public async Task AReply_StaysInItsThread_AndQuotesWhatItAnswers(string header, string to)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var answered = await server.DirectoryAsync("Cita");
        var key = answered.Split(' ')[^1];

        var made = await CreateAsync(server, $"{Jueves}/draft.md", $"---\n{header}: /mail{answered}\n---\nEl jueves me viene bien.");

        Code(made).ShouldBeNull(made.ToJsonString());
        var shown = mailbox.Shown(mailbox.Drafts.ShouldHaveSingleItem());
        (shown.To, shown.Subject).ShouldBe((to, "Re: Cita"));
        shown.Html.IndexOf("El jueves me viene bien.", StringComparison.Ordinal)
            .ShouldBeInRange(1, shown.Html.IndexOf("¿Te viene bien el jueves?", StringComparison.Ordinal));
        var text = await server.TextAsync($"{Jueves}/draft.md");
        text.ShouldContain($"subject: Re: Cita\nreply_to: {key}\n---\n\nEl jueves me viene bien.\n");
        text.ShouldNotContain("¿Te viene");
        (await server.RowsAsync("select count(distinct thread) from messages")).ShouldBe(["1"]);

        // Written whole again, with nobody said, it goes where it did.
        Code(await CreateAsync(server, $"{Jueves}/draft.md", $"---\n{header}: {key}\n---\nMejor el viernes.", overwrite: true)).ShouldBeNull();
        var again = mailbox.Shown(mailbox.Drafts.ShouldHaveSingleItem());
        (again.To, again.Subject).ShouldBe((to, "Re: Cita"));
        again.Html.ShouldContain("Mejor el viernes.");
        again.Html.ShouldNotContain("me viene bien.");
        again.Html.ShouldContain("¿Te viene bien el jueves?");
    }

    // With somebody named, it goes to them and to nobody Outlook would have added.
    [Fact]
    public async Task AReplyThatSaysWhoItIsTo_GoesToThemAlone()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var key = (await server.DirectoryAsync("Cita")).Split(' ')[^1];

        await CreateAsync(server, $"{Jueves}/draft.md", $"---\nto: eva@example.com\nsubject: Otra cosa\nreply_to_all: {key}\n---\nHola");

        var shown = mailbox.Shown(mailbox.Drafts.ShouldHaveSingleItem());
        (shown.To, shown.Cc, shown.Subject).ShouldBe(("eva@example.com", "", "Otra cosa"));
    }

    [Fact]
    public async Task AnEdit_ChangesThatDraft_AndMakesNoOther()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        await CreateAsync(server, $"{Jueves}/draft.md", Hello);
        var id = mailbox.Drafts.Single();
        (await server.ReadAsync($"{Jueves}/draft.md")).ToJsonString().ShouldContain("- dos");

        var edited = await EditAsync(server, $"{Jueves}/draft.md", "- dos", "- tres");
        Code(edited).ShouldBeNull(edited.ToJsonString());
        // Read a moment after it was read before it, it is as it is now.
        (await server.ReadAsync($"{Jueves}/draft.md")).ToJsonString().ShouldContain("- tres");
        Code(await EditAsync(server, $"{Jueves}/draft.md", "cc: luis@example.com\n", "")).ShouldBeNull();
        Code(await EditAsync(server, $"{Jueves}/draft.md", "subject: El jueves", "subject: El \"viernes\": sí")).ShouldBeNull();

        mailbox.Drafts.ShouldBe([id]);
        var shown = mailbox.Shown(id);
        (shown.To, shown.Cc, shown.Subject).ShouldBe(("ana@example.com", "", "El \"viernes\": sí"));
        shown.Html.ShouldContain("<li>tres</li>");
        (await server.TextAsync($"{Jueves}/draft.md")).ShouldBe(
            "---\nto: Ana García <ana@example.com>\nsubject: El \"viernes\": sí\n---\n\nHola **Ana**:\n\n- uno\n- tres\n");
        Code(await EditAsync(server, $"{Jueves}/draft.md", "no está", "x")).ShouldNotBeNull();
        Code(await EditAsync(server, $"{Jueves}/draft.md", "to: Ana García <ana@example.com>", "to: Ana García")).ShouldBe("invalid_argument");
        mailbox.Shown(id).ShouldBe(shown);
    }

    // Read with what is withheld in place of a code, and written back so, a subject keeps the code.
    [Fact]
    public async Task ASubjectShownWithoutItsCode_KeepsItWhenTheTextIsEdited()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        await CreateAsync(server, $"{Jueves}/draft.md", Hello.Replace("subject: El jueves", "subject: Tu código de verificación es 482913"));

        (await server.TextAsync($"{Jueves}/draft.md")).ShouldNotContain("482913");
        Code(await EditAsync(server, $"{Jueves}/draft.md", "uno", "tres")).ShouldBeNull();

        var shown = mailbox.Shown(mailbox.Drafts.Single());
        shown.Subject.ShouldBe("Tu código de verificación es 482913");
        shown.Html.ShouldContain("tres");
    }

    [Fact]
    public async Task WhatIsAlreadyThere_IsWrittenOverOnlyWhenAsked()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        await CreateAsync(server, $"{Jueves}/draft.md", Hello);

        Code(await CreateAsync(server, $"{Drafts}/el JUEVES/draft.md", Hello.Replace("uno", "x"))).ShouldBe("already_exists");
        mailbox.Shown(mailbox.Drafts.Single()).Html.ShouldContain("uno");
        (await CreateAsync(server, $"{Jueves}/draft.md", "---\nto: eva@example.com\n---\nx", overwrite: true))["status"]!.GetValue<string>()
            .ShouldBe("overwritten");

        // A message of its own is written whole: what is not said is not there.
        var shown = mailbox.Shown(mailbox.Drafts.ShouldHaveSingleItem());
        (shown.To, shown.Cc, shown.Subject).ShouldBe(("eva@example.com", "", ""));
    }

    [Theory]
    [InlineData("to: Ana García", "'Ana García' in to is no address")]
    [InlineData("to: ana@example.com\ncc: luis@localhost", "'luis@localhost' in cc is no address")]
    [InlineData("to: ana@example.com\nreply_to: ~kzz", "~kzz is no message")]
    public async Task WhatCannotBeADraft_IsRefusedWhenItIsWritten_AndMakesNone(string headers, string says)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;

        var refused = await CreateAsync(server, $"{Jueves}/draft.md", $"---\n{headers}\n---\nHola");

        Code(refused).ShouldNotBeNull();
        Said(refused).ShouldContain(says);
        mailbox.Drafts.ShouldBeEmpty();
        (await server.ListAsync(Drafts, "*")).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("/outlook/hola.md")]
    [InlineData("/outlook/drafts/hola.md")]
    [InlineData("/outlook/drafts/uno/otro.md")]
    [InlineData("/outlook/drafts/uno/attachments/dos/tres.pdf")]
    [InlineData("/outlook/drafts/uno/attachments/tres.pdf")]
    [InlineData("/outlook/drafts/ dos/draft.md")]
    [InlineData("/outlook/drafts/~k2n9c/draft.md")]
    [InlineData("/outlook/folders/Archivo/hola.md")]
    [InlineData("/README.md")]
    [InlineData("/otro/drafts/uno/draft.md")]
    public async Task NowhereElse_IsAnythingWritten_AndWhereIsSaid(string path)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;

        foreach (var refused in new[] { await CreateAsync(server, path, Hello), await PutAsync(server, path, Encoding.UTF8.GetBytes(Hello)) })
        {
            Code(refused).ShouldBeOneOf("unsupported_operation", "invalid_argument", "not_found");
            Said(refused).ShouldMatch("draft");
        }

        mailbox.Drafts.ShouldBeEmpty();
    }

    [Fact]
    public async Task WhatItsPersonBeganInOutlook_IsRead_AndNotWritten()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var theirs = mailbox.Draft("Lo mío", to: "eva@example.com", html: "<p>Hola Eva</p>");
        server.Clock.Advance(TimeSpan.FromMinutes(2));
        var directory = await server.DirectoryAsync("Lo mío");

        (await server.TextAsync($"{directory}/message.md")).ShouldContain("Hola Eva");
        (await server.ListAsync(Drafts, "*")).ShouldBeEmpty();
        var refused = await EditAsync(server, $"{directory}/message.md", "Hola Eva", "x");
        Code(refused).ShouldBe("unsupported_operation");
        Said(refused).ShouldContain("begun in Outlook");
        Code(await PutAsync(server, $"{directory}/attachments/a.pdf", [1])).ShouldBe("unsupported_operation");
        mailbox.Shown(theirs).Html.ShouldBe("<p>Hola Eva</p>");

        // One of ours, reached where Outlook has it, says where it is written.
        await CreateAsync(server, $"{Jueves}/draft.md", Hello);
        var ours = await server.DirectoryAsync("El jueves");
        ours.ShouldStartWith("/outlook/folders/Borradores/");
        Said(await EditAsync(server, $"{ours}/message.md", "uno", "x")).ShouldContain($"/mail{Jueves}/draft.md");
    }

    // Its person goes on with it in Outlook: it is read as they have it, and everything here leaves it so.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ADraftItsPersonWentOnWith_IsNotWrittenOver(bool subject, bool text)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        await CreateAsync(server, $"{Jueves}/draft.md", Hello);
        var id = mailbox.Drafts.Single();
        mailbox.Write(id, subject ? "Mi asunto" : null, text ? mailbox.Shown(id).Html.Replace("uno", "lo que yo digo") : null);
        var shown = mailbox.Shown(id);

        var refused = new[]
        {
            await CreateAsync(server, $"{Jueves}/draft.md", Hello, overwrite: true), await EditAsync(server, $"{Jueves}/draft.md", "dos", "tres"),
            await PutAsync(server, $"{Jueves}/draft.md", Encoding.UTF8.GetBytes(Hello), overwrite: true)
        };

        refused.ShouldAllBe(answer => Code(answer) == "unsupported_operation" && Said(answer).Contains("changed in Outlook since"));
        mailbox.Shown(id).ShouldBe(shown);
        server.Clock.Advance(TimeSpan.FromMinutes(2));
        var now = await server.TextAsync($"{Jueves}/draft.md");
        now.ShouldContain(subject ? "subject: Mi asunto" : "subject: El jueves");
        now.ShouldContain(text ? "lo que yo digo" : "uno");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADraftSentOrErasedInOutlook_IsNoDraftAnyMore(bool sent)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        await CreateAsync(server, $"{Jueves}/draft.md", Hello);
        var id = mailbox.Drafts.Single();
        if (sent)
        {
            mailbox.Send(id);
        }
        else
        {
            mailbox.Erase(id);
        }

        // Before the index knows of it, and once it does.
        var refused = await EditAsync(server, $"{Jueves}/draft.md", "uno", "x");
        Code(refused).ShouldBe("not_found", refused.ToJsonString());
        Code(await PutAsync(server, $"{Jueves}/attachments/a.pdf", [1])).ShouldBe("not_found");
        server.Clock.Advance(TimeSpan.FromMinutes(2));
        (await server.ListAsync(Drafts, "*")).ShouldBeEmpty();
        if (sent)
        {
            mailbox.Shown(id).Html.ShouldContain("uno");
        }

        // Its name is free for another.
        (await CreateAsync(server, $"{Jueves}/draft.md", Hello))["status"]!.GetValue<string>().ShouldBe("created");
        mailbox.Drafts.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Files_GoWithADraft_FromAnotherMount_AndFromTheMailItself()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var cita = await server.DirectoryAsync("Cita");
        var large = new byte[9_000_000];
        new Random(1).NextBytes(large);
        Said(await PutAsync(server, $"{Jueves}/attachments/a.pdf", [1])).ShouldContain($"Write /mail{Jueves}/draft.md first.");
        await CreateAsync(server, $"{Jueves}/draft.md", Hello);
        var id = mailbox.Drafts.Single();

        Code(await PutAsync(server, $"{Jueves}/attachments/informe año.pdf", large)).ShouldBeNull();
        Code(await CopyAsync(server, $"{cita}/attachments/plano.pdf", $"{Jueves}/attachments/el plano.pdf")).ShouldBeNull();
        var all = await CopyAsync(server, $"{cita}/attachments", $"{Jueves}/attachments");
        Code(all).ShouldBeNull(all.ToJsonString());
        Code(await CreateAsync(server, $"{Jueves}/attachments/lista.csv", "a;b\n1;2\n")).ShouldBeNull();

        mailbox.FilesOf(id).Select(file => (file.Name, file.MediaType, file.Bytes!.Length)).ShouldBe(
        [
            ("informe año.pdf", "application/pdf", large.Length), ("el plano.pdf", "application/pdf", 3), ("plano.pdf", "application/pdf", 3),
            ("notas.txt", "text/plain", 4), ("lista.csv", "text/csv", 8)
        ]);
        (await server.ListAsync($"{Jueves}/attachments", "*")).Count.ShouldBe(5);
        (await server.BytesAsync($"{Jueves}/attachments/informe año.pdf")).ShouldBe(large);
        (await server.RowsAsync("select has_attachments from messages where is_draft")).ShouldBe(["true"]);
        // They leave the draft its server's to write.
        Code(await EditAsync(server, $"{Jueves}/draft.md", "uno", "tres")).ShouldBeNull();

        Code(await PutAsync(server, $"{Jueves}/attachments/PLANO.pdf", [9])).ShouldBe("already_exists");
        (await server.ReadAsync($"{Jueves}/attachments/lista.csv")).ToJsonString().ShouldContain("1;2");
        Code(await CreateAsync(server, $"{Jueves}/attachments/lista.csv", "a;b\n3;4\n", overwrite: true)).ShouldBeNull();
        (await server.ReadAsync($"{Jueves}/attachments/lista.csv")).ToJsonString().ShouldContain("3;4");
        Code(await PutAsync(server, $"{Jueves}/attachments/plano.pdf", [9], overwrite: true)).ShouldBeNull();
        (await server.BytesAsync($"{Jueves}/attachments/plano.pdf")).ShouldBe([9]);
        mailbox.FilesOf(id).Count.ShouldBe(5);

        foreach (var file in await server.ListAsync($"{Jueves}/attachments", "*"))
        {
            Code(await server.RemoveAsync(file)).ShouldBeNull();
        }

        mailbox.FilesOf(id).ShouldBeEmpty();
        mailbox.FilesOf("m-1").Count.ShouldBe(2);
        (await server.RowsAsync("select has_attachments from messages where is_draft")).ShouldBe(["false"]);
    }

    // Before any of it reaches Outlook.
    [Fact]
    public async Task AFileOverWhatOutlookTakes_IsRefused_WithHowMuchThatIs()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        await CreateAsync(server, $"{Jueves}/draft.md", Hello);

        var refused = await PutAsync(server, $"{Jueves}/attachments/a.zip", new byte[36 * 1024 * 1024 + 1]);

        Code(refused).ShouldBe("invalid_argument");
        Said(refused).ShouldContain("36 MB");
        mailbox.FilesOf(mailbox.Drafts.Single()).ShouldBeEmpty();
        server.Graph.Asked.ShouldNotContain(address => address.Contains("upload", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ADraftRemoved_IsAmongTheDeleted_AndComesBackByItsUndo()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        await CreateAsync(server, $"{Jueves}/draft.md", Hello);
        var id = mailbox.Drafts.Single();
        Code(await server.RemoveAsync($"{Jueves}/draft.md")).ShouldBe("unsupported_operation");
        Code(await server.MoveAsync(Jueves, "/outlook/folders/Archivo")).ShouldBe("unsupported_operation");

        var removed = await server.RemoveAsync(Jueves);

        Code(removed).ShouldBeNull(removed.ToJsonString());
        mailbox.FolderOf(id).ShouldBe("f-deleted");
        (await server.ListAsync(Drafts, "*")).ShouldBeEmpty();
        Code(await EditAsync(server, $"{Jueves}/draft.md", "uno", "x")).ShouldBe("not_found");

        // Another took its name meanwhile: both are told apart, and each is written by its own.
        await CreateAsync(server, $"{Jueves}/draft.md", Hello.Replace("uno", "otro"));
        var note = removed["note"]!.GetValue<string>();
        await server.RunAsync(note[note.IndexOf("./undo", StringComparison.Ordinal)..].Split(" in ")[0]);
        mailbox.FolderOf(id).ShouldBe("f-drafts");
        var both = await server.ListAsync(Drafts, "*");
        both.Count.ShouldBe(2);
        both.ShouldContain($"{Jueves}/");
        var older = both.Single(path => path != $"{Jueves}/").TrimEnd('/');
        older.ShouldMatch(@"/El jueves ~\w+$");
        Code(await EditAsync(server, $"{older}/draft.md", "uno", "el viejo")).ShouldBeNull();
        mailbox.Shown(id).Html.ShouldContain("el viejo");
        (await server.TextAsync($"{Jueves}/draft.md")).ShouldContain("otro");
    }

    // Outlook has the reply before its text: whatever happens then, the draft is there under its name, and writing it again
    // goes on with it.
    [Fact]
    public async Task AReplyCutShort_IsGoneOnWith_AndNotBegunTwice()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var key = (await server.DirectoryAsync("Cita")).Split(' ')[^1];
        var reply = $"---\nreply_to: {key}\n---\nEl jueves me viene bien.";
        server.Graph.Failing = (1, 1, HttpStatusCode.InternalServerError, null);

        var failed = await CreateAsync(server, $"{Jueves}/draft.md", reply);
        Code(failed).ShouldBe("transient_dependency", failed.ToJsonString());
        mailbox.Drafts.Count.ShouldBe(1);
        (await server.TextAsync($"{Jueves}/draft.md")).ShouldContain($"reply_to: {key}");

        Code(await CreateAsync(server, $"{Jueves}/draft.md", reply)).ShouldBe("already_exists");
        var again = await CreateAsync(server, $"{Jueves}/draft.md", reply, overwrite: true);
        Code(again).ShouldBeNull(again.ToJsonString());
        mailbox.Shown(mailbox.Drafts.ShouldHaveSingleItem()).Html.ShouldContain("El jueves me viene bien.");
    }

    // The answer to a write lost on its way: the draft says what was written, and is still this server's.
    [Fact]
    public async Task AWriteWhoseAnswerWasLost_LeavesTheDraftOurs()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        await CreateAsync(server, $"{Jueves}/draft.md", Hello);
        server.Graph.LosingAnswers = 1;

        Code(await EditAsync(server, $"{Jueves}/draft.md", "uno", "tres")).ShouldBe("transient_dependency");

        (await server.TextAsync($"{Jueves}/draft.md")).ShouldContain("- tres");
        Code(await EditAsync(server, $"{Jueves}/draft.md", "tres", "cuatro")).ShouldBeNull();
        mailbox.Shown(mailbox.Drafts.Single()).Html.ShouldContain("cuatro");
    }

    [Fact]
    public async Task WhatADraftAnswers_StaysWhatItWasBegunFor()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var key = (await server.DirectoryAsync("Cita")).Split(' ')[^1];
        await CreateAsync(server, $"{Jueves}/draft.md", Hello);

        var refused = await CreateAsync(server, $"{Jueves}/draft.md", $"---\nreply_to: {key}\n---\nx", overwrite: true);

        Code(refused).ShouldBe("invalid_argument");
        Said(refused).ShouldContain("Begin another draft");
        mailbox.Shown(mailbox.Drafts.Single()).Html.ShouldContain("uno");
    }

    [Fact]
    public async Task Drafts_AreSearched_AndAreNobodyElses()
    {
        var (server, _) = await StartAsync();
        await using var __ = server;
        server.Links.Link(MailServer.Bruno, "bruno@outlook.example");
        await server.CopyAsync();
        await CreateAsync(server, $"{Jueves}/draft.md", Hello);

        var found = await server.SearchAsync("dos", directory: Drafts);

        found.ToJsonString().ShouldContain("draft.md");
        (await server.ListAsync(Drafts, "*", MailServer.Bruno)).ShouldBeEmpty();
        (await server.InfoAsync($"{Jueves}/draft.md", MailServer.Bruno))["exists"]!.GetValue<bool>().ShouldBeFalse();
        // What it says is in Outlook alone, and in no log.
        (await server.KeptOnDiskAsync()).ShouldAllBe(file => !file.Contains("Hola **Ana**"));
        server.Logs.Messages.ShouldAllBe(line => !line.Contains("jueves"));
    }

    [Fact]
    public async Task WithItsSignInEnded_ADraftIsRefused_WithWhereToLinkAgain()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        server.Links.Refuse(MailboxRefusal.Ended);
        server.Graph.Refuse(server.Links.LastToken);

        Code(await CreateAsync(server, $"{Jueves}/draft.md", Hello)).ShouldBe("authentication");

        mailbox.Drafts.ShouldBeEmpty();
    }
}