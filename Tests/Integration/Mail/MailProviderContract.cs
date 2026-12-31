using Domain.Contracts;
using Domain.DTOs.Mail;
using Domain.Tools.Mail.Contacts;
using Domain.Tools.Mail.Rules;
using Shouldly;

namespace Tests.Integration.Mail;

// What the mail server counts on from whoever keeps a mailbox. A provider is held to it by a subclass that opens one and
// changes it as its person would.
public abstract class MailProviderContract
{
    protected static readonly DateTimeOffset _noon = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    protected interface IMailbox
    {
        IMailProvider Provider { get; }
        string Inbox { get; }
        string Archive { get; }
        string Receive(string subject, DateTimeOffset at, string text = "", string html = "", params IReadOnlyList<ProviderFile> files);
        bool IsRead(string id);
        bool IsFlagged(string id);
        string FolderOf(string id);
        void MarkRead(string id);
        void Move(string id, string folder);
        void Erase(string id);
        void LoseCursors();
        void AddFolder(string name, string under);
        void RemoveFolder(string id);
        // Whom a draft is to as its person sees it, and what about; and changed, or sent, by them.
        (string To, string Cc, string Bcc, string Subject) Shown(string draft);
        void Rewrite(string draft, string subject);
        void Send(string draft);
        void SignInEnds();
        void GoesAway();
    }

    // Bytes, or another message by its subject and text.
    protected sealed record ProviderFile(string Name, byte[]? Bytes, bool IsInline = false, string? Subject = null, string? Text = null);

    protected abstract Task<IMailbox> OpenAsync();

    [Fact]
    public async Task ItsFolders_AreAllNamed_WithWhatTheMailboxsOwnAreFor()
    {
        var mailbox = await OpenAsync();
        mailbox.AddFolder("Facturas", under: mailbox.Inbox);

        var folders = await mailbox.Provider.FoldersAsync(CancellationToken.None);

        folders.Where(f => f.Role is not null).Select(f => f.Role!.Value).ShouldBe(
        [
            MailFolderRole.Inbox, MailFolderRole.Drafts, MailFolderRole.Sent, MailFolderRole.Archive, MailFolderRole.Junk,
            MailFolderRole.Deleted
        ], ignoreOrder: true);
        var made = folders.Single(f => f.Name == "Facturas");
        (made.ParentId, made.Role).ShouldBe((mailbox.Inbox, null));
        folders.Single(f => f.Role == MailFolderRole.Inbox).ParentId.ShouldNotBeOneOf([.. folders.Select(f => f.Id)]);
    }

    [Fact]
    public async Task FromNoCursor_AFolderIsReadWhole_NewestFirst()
    {
        var mailbox = await OpenAsync();
        var ids = Enumerable.Range(0, 25).Select(i => mailbox.Receive($"message {i}", _noon.AddHours(-i), text: $"how message {i} begins")).ToList();

        var (pages, _) = await ReadAsync(mailbox, cursor: null);

        pages.Count.ShouldBeGreaterThan(1);
        var read = pages.SelectMany(p => p.Messages).ToList();
        read.Select(m => m.Id).ShouldBe(ids);
        read.ShouldAllBe(m => m.IsWhole);
        var first = read[0];
        (first.Subject, first.ReceivedAt, first.IsRead, first.IsFlagged, first.IsDraft, first.HasAttachments, first.Importance)
            .ShouldBe(("message 0", _noon, false, false, false, false, MailImportance.Normal));
        first.From.ShouldBe(new MailAddress("Iberdrola", "Facturas@iberdrola.example"));
        first.To.ShouldBe([new MailAddress("Ana", "ana@outlook.example")]);
        first.Cc.ShouldBe([]);
        first.Categories.ShouldBe([]);
        first.ThreadId.ShouldNotBeNullOrEmpty();
        first.Preview.ShouldBe("how message 0 begins");
    }

    [Fact]
    public async Task FromTheLastCursor_OnlyWhatHappenedSinceIsRead()
    {
        var mailbox = await OpenAsync();
        var kept = mailbox.Receive("kept", _noon.AddHours(-3));
        var moved = mailbox.Receive("moved", _noon.AddHours(-2));
        var erased = mailbox.Receive("erased", _noon.AddHours(-1));
        var (_, inbox) = await ReadAsync(mailbox, cursor: null);
        var (_, archive) = await ReadAsync(mailbox, cursor: null, mailbox.Archive);

        mailbox.MarkRead(kept);
        mailbox.Move(moved, mailbox.Archive);
        mailbox.Erase(erased);
        var arrived = mailbox.Receive("new", _noon);
        var (inInbox, onward) = await ReadAsync(mailbox, inbox);
        var (inArchive, _) = await ReadAsync(mailbox, archive, mailbox.Archive);

        var messages = inInbox.SelectMany(p => p.Messages).ToDictionary(m => m.Id);
        messages.Keys.ShouldBe([kept, arrived], ignoreOrder: true);
        messages[kept].IsRead.ShouldBe(true);
        messages[arrived].Subject.ShouldBe("new");
        messages[arrived].IsWhole.ShouldBeTrue();
        inInbox.SelectMany(p => p.Left).ShouldBe([moved, erased], ignoreOrder: true);
        // The same id where it went to.
        inArchive.SelectMany(p => p.Messages).ShouldHaveSingleItem().Id.ShouldBe(moved);
        (await ReadAsync(mailbox, onward)).Pages.ShouldAllBe(p => p.Messages.Count == 0 && p.Left.Count == 0);
    }

    // Of many at once, each is told apart, and one that is not made holds up no other.
    [Fact]
    public async Task AChange_IsMade_AndSaidOfEachMessage()
    {
        var mailbox = await OpenAsync();
        mailbox.AddFolder("gone", under: mailbox.Inbox);
        var gone = (await mailbox.Provider.FoldersAsync(CancellationToken.None)).Single(folder => folder.Name == "gone").Id;
        mailbox.RemoveFolder(gone);
        var ids = Enumerable.Range(0, 30).Select(i => mailbox.Receive($"message {i}", _noon.AddHours(-i))).ToList();
        mailbox.Erase(ids[3]);

        var moved = await mailbox.Provider.ChangeAsync(
            [.. ids.Select((id, i) => new MailChange.Move(id, i == 7 ? gone : mailbox.Archive))], CancellationToken.None);
        var marked = await mailbox.Provider.ChangeAsync(
            [
                new MailChange.Mark(ids[0], IsRead: true, IsFlagged: null), new MailChange.Mark(ids[1], IsRead: null, IsFlagged: true),
                new MailChange.Mark(ids[3], IsRead: true, IsFlagged: null)
            ], CancellationToken.None);
        var alone = await mailbox.Provider.ChangeAsync([new MailChange.Mark(ids[1], IsRead: null, IsFlagged: false)], CancellationToken.None);

        moved.ShouldBe(ids.Select((_, i) => i switch
        {
            3 => MailChanged.Gone,
            7 => MailChanged.FolderGone,
            _ => MailChanged.Done
        }));
        ids.Where((_, i) => i != 3 && i != 7).ShouldAllBe(id => mailbox.FolderOf(id) == mailbox.Archive);
        mailbox.FolderOf(ids[7]).ShouldBe(mailbox.Inbox);
        marked.ShouldBe([MailChanged.Done, MailChanged.Done, MailChanged.Gone]);
        alone.ShouldBe([MailChanged.Done]);
        (mailbox.IsRead(ids[0]), mailbox.IsFlagged(ids[0]), mailbox.IsRead(ids[1]), mailbox.IsFlagged(ids[1]))
            .ShouldBe((true, false, false, false));
    }

    // A folder is made, renamed and moved with its id kept, and refused where its name is taken.
    [Fact]
    public async Task AFolder_IsMadeRenamedAndMoved_AndRefusedWhereItsNameIsTaken()
    {
        var mailbox = await OpenAsync();
        async Task<MailFolder> named(string name) =>
            (await mailbox.Provider.FoldersAsync(CancellationToken.None)).Single(folder => folder.Name == name);
        var bills = (await mailbox.Provider.MakeFolderAsync(null, "Bills", CancellationToken.None)).ShouldNotBeNull();
        var year = (await mailbox.Provider.MakeFolderAsync(bills.Id, "2026", CancellationToken.None)).ShouldNotBeNull();
        var other = (await mailbox.Provider.MakeFolderAsync(mailbox.Inbox, "2026", CancellationToken.None)).ShouldNotBeNull();

        (await mailbox.Provider.MakeFolderAsync(null, "bills", CancellationToken.None)).ShouldBeNull();
        (await mailbox.Provider.MakeFolderAsync(null, "", CancellationToken.None)).ShouldBeNull();
        (await named("Bills")).ShouldBe(bills);
        year.ParentId.ShouldBe(bills.Id);

        var changed = await Task.WhenAll(new MailChange[]
        {
            new MailChange.MoveFolder(other.Id, bills.Id), new MailChange.MoveFolder(bills.Id, year.Id),
            new MailChange.MoveFolder(mailbox.Archive, bills.Id), new MailChange.RenameFolder(mailbox.Archive, "x")
        }.Select(async change => (await mailbox.Provider.ChangeAsync([change], CancellationToken.None)).Single()));
        changed.ShouldBe([MailChanged.Refused, MailChanged.Refused, MailChanged.Refused, MailChanged.Refused]);

        (await mailbox.Provider.ChangeAsync([new MailChange.RenameFolder(year.Id, "2027")], CancellationToken.None)).ShouldBe([MailChanged.Done]);
        (await mailbox.Provider.ChangeAsync([new MailChange.MoveFolder(year.Id, mailbox.Archive)], CancellationToken.None)).ShouldBe([MailChanged.Done]);
        var moved = await named("2027");
        (moved.Id, moved.ParentId, moved.IsOwn).ShouldBe((year.Id, mailbox.Archive, false));
        (await mailbox.Provider.ChangeAsync([new MailChange.MoveFolder(year.Id, null)], CancellationToken.None)).ShouldBe([MailChanged.Done]);
        (await named("2027")).ParentId.ShouldBe((await named("Bills")).ParentId);

        mailbox.RemoveFolder(bills.Id);
        (await mailbox.Provider.ChangeAsync([new MailChange.RenameFolder(bills.Id, "x")], CancellationToken.None)).ShouldBe([MailChanged.Gone]);
        (await mailbox.Provider.ChangeAsync([new MailChange.MoveFolder(year.Id, bills.Id)], CancellationToken.None)).ShouldBe([MailChanged.FolderGone]);
        (await mailbox.Provider.MakeFolderAsync(bills.Id, "x", CancellationToken.None)).ShouldBeNull();
        (await mailbox.Provider.FoldersAsync(CancellationToken.None)).Single(folder => folder.Id == mailbox.Archive).IsOwn.ShouldBeTrue();
    }

    // Among the drafts of the mailbox, and written over only as the version that was read.
    [Fact]
    public async Task ADraft_IsMade_Read_AndWrittenOver_AndNotWhereItIsAnotherByNow()
    {
        var mailbox = await OpenAsync();
        var made = await mailbox.Provider.MakeDraftAsync(new DraftParts
        {
            To = [new MailAddress("Ana García", "ana@example.com"), new MailAddress("", "luis@example.com")],
            Cc = [], Bcc = [new MailAddress("", "eva@example.com")], Subject = "El jueves", Html = "<p>Hola</p>"
        }, CancellationToken.None);

        made.End.ShouldBe(ChangeEnd.Done);
        var draft = made.Draft!;
        var id = draft.Envelope.Id;
        mailbox.Shown(id).ShouldBe(("ana@example.com, luis@example.com", "", "eva@example.com", "El jueves"));
        (draft.Envelope.IsWhole, draft.Envelope.IsDraft, draft.FolderId).ShouldBe((true, true, mailbox.FolderOf(id)));
        (await foldersAsync())[MailFolderRole.Drafts].ShouldBe(draft.FolderId);
        var read = (await mailbox.Provider.DraftAsync(id, CancellationToken.None)).Draft!;
        (read.Version, read.Html, read.Envelope.Subject).ShouldBe((draft.Version, draft.Html, "El jueves"));
        read.Html.ShouldContain("<p>Hola</p>");
        read.Envelope.To!.Select(one => one.Address).ShouldBe(["ana@example.com", "luis@example.com"]);
        read.Bcc.ShouldHaveSingleItem().Address.ShouldBe("eva@example.com");

        // What is not said stays.
        var changed = await mailbox.Provider.ChangeDraftAsync(
            id, read.Version, new DraftParts { To = [], Html = "<p>Adiós</p>" }, CancellationToken.None);
        (changed.End, changed.Draft!.Version == read.Version).ShouldBe((ChangeEnd.Done, false));
        changed.Draft.Html.ShouldContain("<p>Adiós</p>");
        mailbox.Shown(id).ShouldBe(("", "", "eva@example.com", "El jueves"));

        mailbox.Rewrite(id, "El viernes");
        (await mailbox.Provider.ChangeDraftAsync(id, changed.Draft.Version, new DraftParts { Subject = "x" }, CancellationToken.None))
            .ShouldBe(new DraftAnswer(ChangeEnd.Changed));
        mailbox.Shown(id).Subject.ShouldBe("El viernes");

        mailbox.Send(id);
        (await mailbox.Provider.DraftAsync(id, CancellationToken.None)).ShouldBe(new DraftAnswer(ChangeEnd.Gone));
        mailbox.Erase(id);
        (await mailbox.Provider.DraftAsync(id, CancellationToken.None)).End.ShouldBe(ChangeEnd.Gone);
        (await mailbox.Provider.ChangeDraftAsync(id, read.Version, new DraftParts { Subject = "x" }, CancellationToken.None))
            .End.ShouldBe(ChangeEnd.Gone);

        async Task<Dictionary<MailFolderRole, string>> foldersAsync() =>
            (await mailbox.Provider.FoldersAsync(CancellationToken.None)).Where(f => f.Role is not null).ToDictionary(f => f.Role!.Value, f => f.Id);
    }

    [Fact]
    public async Task AnAnswer_IsBegunInItsThread_ToWhoeverWrote_WithWhatItAnswers()
    {
        var mailbox = await OpenAsync();
        var asked = mailbox.Receive("¿El jueves?", _noon, html: "<p>¿Te viene bien?</p>");
        var thread = (await ReadAsync(mailbox, cursor: null)).Pages[0].Messages.Single().ThreadId;

        foreach (var toAll in new[] { false, true })
        {
            var begun = (await mailbox.Provider.AnswerAsync(asked, toAll, CancellationToken.None)).Draft!;

            (begun.Envelope.ThreadId, begun.Envelope.IsDraft).ShouldBe((thread, true));
            begun.Html.ShouldContain("¿Te viene bien?");
            mailbox.Shown(begun.Envelope.Id).ShouldBe(("Facturas@iberdrola.example", "", "", "Re: ¿El jueves?"));
        }

        mailbox.Erase(asked);
        (await mailbox.Provider.AnswerAsync(asked, toAll: false, CancellationToken.None)).ShouldBe(new DraftAnswer(ChangeEnd.Gone));
    }

    // Of any size it says it takes, whole, and taken out again.
    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(3 * 1024 * 1024 - 1)]
    [InlineData(3 * 1024 * 1024)]
    [InlineData(7_000_001)]
    public async Task AFile_GoesWithADraft_AndIsTakenOut(int size)
    {
        var mailbox = await OpenAsync();
        size.ShouldBeLessThan((int)mailbox.Provider.MostFileBytes);
        var bytes = new byte[size];
        new Random(size).NextBytes(bytes);
        var id = (await mailbox.Provider.MakeDraftAsync(new DraftParts { Subject = "x" }, CancellationToken.None)).Draft!.Envelope.Id;

        (await mailbox.Provider.AttachAsync(id, new DraftAttachment("el año.pdf", "application/pdf", bytes), CancellationToken.None)).ShouldBe(ChangeEnd.Done);

        var file = (await mailbox.Provider.AttachmentsAsync(id, CancellationToken.None)).ShouldHaveSingleItem();
        (file.Name, file.MediaType, file.IsInline).ShouldBe(("el año.pdf", "application/pdf", false));
        (await mailbox.Provider.OpenAsync(id, file, CancellationToken.None)).ShouldBeOfType<AttachmentContent.File>().Bytes.ShouldBe(bytes);
        (await mailbox.Provider.DetachAsync(id, file.Id, CancellationToken.None)).ShouldBe(ChangeEnd.Done);
        (await mailbox.Provider.AttachmentsAsync(id, CancellationToken.None)).ShouldBeEmpty();
        (await mailbox.Provider.DetachAsync(id, file.Id, CancellationToken.None)).ShouldBe(ChangeEnd.Gone);
        mailbox.Erase(id);
        (await mailbox.Provider.AttachAsync(id, new DraftAttachment("x", "text/plain", bytes), CancellationToken.None)).ShouldBe(ChangeEnd.Gone);
    }

    [Fact]
    public async Task ADraftSent_IsTheSameMessage_AndADraftNoMore()
    {
        var mailbox = await OpenAsync();
        var parts = new DraftParts { To = [new MailAddress("", "ana@example.com")], Subject = "x", Html = "<p>Hola</p>" };
        var id = (await mailbox.Provider.MakeDraftAsync(parts, CancellationToken.None)).Draft!.Envelope.Id;
        var from = mailbox.FolderOf(id);

        (await mailbox.Provider.SendAsync(id, CancellationToken.None)).End.ShouldBe(ChangeEnd.Done);

        mailbox.FolderOf(id).ShouldNotBe(from);
        (await mailbox.Provider.DraftAsync(id, CancellationToken.None)).End.ShouldBe(ChangeEnd.Gone);
        (await mailbox.Provider.SendAsync(id, CancellationToken.None)).End.ShouldNotBe(ChangeEnd.Done);
        mailbox.Erase(id);
        (await mailbox.Provider.SendAsync(id, CancellationToken.None)).End.ShouldBe(ChangeEnd.Gone);
    }

    [Fact]
    public async Task ADraftToNobody_IsRefused_AndStaysOne()
    {
        var mailbox = await OpenAsync();
        var id = (await mailbox.Provider.MakeDraftAsync(new DraftParts { Subject = "x" }, CancellationToken.None)).Draft!.Envelope.Id;

        (await mailbox.Provider.SendAsync(id, CancellationToken.None)).End.ShouldBe(ChangeEnd.Refused);

        (await mailbox.Provider.DraftAsync(id, CancellationToken.None)).End.ShouldBe(ChangeEnd.Done);
    }

    // Everything a rule may hold, whether its provider leaves alone what a change says nothing of or takes it away.
    [SkippableFact]
    public async Task ARule_IsMade_Changed_AndRemoved_AsItWasSaid()
    {
        var mailbox = await OpenAsync();
        Skip.If(mailbox.Provider.Rules is null, "it has no rules");
        var rules = mailbox.Provider.Rules!;
        var whole = new MailRule("", "Facturas", 3, IsOn: true)
        {
            When = [.. RuleTerms.Conditions.Select(said)],
            Unless = [new RuleTerm("subject_contains", ["urgente"])],
            Do = [.. RuleTerms.Actions.Where(kind => !kind.IsRefused).Select(said)]
        };

        var made = (await rules.MakeAsync(whole, CancellationToken.None)).Rule!;

        shouldSay(made, whole);
        shouldSay((await rules.AllAsync(CancellationToken.None)).ShouldHaveSingleItem(), whole);

        var less = made with
        {
            Name = "Luz",
            Order = 1,
            IsOn = false,
            When = [new RuleTerm("from", ["b@example.com"])],
            Unless = [],
            Do = [new RuleTerm("mark_read", ["true"])]
        };
        var changed = await rules.ChangeAsync(made, less, CancellationToken.None);
        changed.End.ShouldBe(ChangeEnd.Done);
        shouldSay(changed.Rule!, less);
        shouldSay((await rules.AllAsync(CancellationToken.None)).ShouldHaveSingleItem(), less);

        (await rules.RemoveAsync(made.Id, CancellationToken.None)).End.ShouldBe(ChangeEnd.Done);
        (await rules.AllAsync(CancellationToken.None)).ShouldBeEmpty();
        (await rules.RemoveAsync(made.Id, CancellationToken.None)).End.ShouldBe(ChangeEnd.Gone);
        (await rules.ChangeAsync(made, less, CancellationToken.None)).End.ShouldBe(ChangeEnd.Gone);

        RuleTerm said(RuleTermKind kind) => new(kind.Name, kind.Takes switch
        {
            RuleValue.Flag => ["true"],
            RuleValue.Number => [kind.Name == RuleTerms.MinSize ? "10" : "2000"],
            RuleValue.OneOf => [kind.Choices[^1]],
            RuleValue.Folder => [mailbox.Archive],
            RuleValue.People => ["ana@example.com", "luis@example.com"],
            _ => ["uno", "dos"]
        });

        static void shouldSay(MailRule rule, MailRule expected)
        {
            (rule.Name, rule.Order, rule.IsOn, rule.Unknown.Count, rule.IsInError, rule.IsReadOnly).ShouldBe((expected.Name, expected.Order, expected.IsOn, 0, false, false));
            written(rule.When).ShouldBe(written(expected.When), ignoreOrder: true);
            written(rule.Unless).ShouldBe(written(expected.Unless), ignoreOrder: true);
            written(rule.Do).ShouldBe(written(expected.Do), ignoreOrder: true);
        }

        static IEnumerable<string> written(IEnumerable<RuleTerm> terms) => terms.Select(term => $"{term.Name}: {string.Join('|', term.Values)}");
    }

    [SkippableFact]
    public async Task AContact_IsMade_ChangedInOnePart_AndRemoved()
    {
        var mailbox = await OpenAsync();
        Skip.If(mailbox.Provider.Contacts is null, "it has no contacts");
        var contacts = mailbox.Provider.Contacts!;
        var whole = new MailContact("") { Parts = [.. ContactParts.All.Select(said)] };

        var made = (await contacts.MakeAsync(whole, CancellationToken.None)).Contact!;

        ContactFile.Write(made).ShouldBe(ContactFile.Write(whole));
        ContactFile.Write((await contacts.AllAsync(CancellationToken.None)).ShouldHaveSingleItem()).ShouldBe(ContactFile.Write(whole));

        // One part another, one gone, and one of an address: the rest is as it was, its name included.
        var less = made with
        {
            Parts =
            [
                .. made.Parts.Where(part => part.Name is not ("mobile" or "notes" or "home_phones" or "birthday" or "home_address" or "other_address")),
                new ContactPart("mobile", ["+34 611"]), new ContactPart("home_address", ["Calle Mayor 2", "", "Madrid", "", ""])
            ]
        };
        var changed = await contacts.ChangeAsync(made, less, CancellationToken.None);
        changed.End.ShouldBe(ChangeEnd.Done);
        ContactFile.Write(changed.Contact!).ShouldBe(ContactFile.Write(less));
        ContactFile.Write((await contacts.AllAsync(CancellationToken.None)).ShouldHaveSingleItem()).ShouldBe(ContactFile.Write(less));

        (await contacts.RemoveAsync(made.Id, CancellationToken.None)).End.ShouldBe(ChangeEnd.Done);
        (await contacts.AllAsync(CancellationToken.None)).ShouldBeEmpty();
        (await contacts.RemoveAsync(made.Id, CancellationToken.None)).End.ShouldBe(ChangeEnd.Gone);

        static ContactPart said(ContactPartKind kind) => new(kind.Name, kind.Takes switch
        {
            ContactValue.Address => ["Calle Mayor 1", "28013", "Madrid", "Madrid", "España"],
            ContactValue.Day => ["1990-05-01"],
            ContactValue.Emails => ["ana@example.com", "ana@example.org"],
            ContactValue.Several => ["uno", "dos"],
            _ => [$"{kind.Name} é\nx"]
        });
    }

    [Fact]
    public async Task ACursorItNoLongerKnows_IsLost()
    {
        var mailbox = await OpenAsync();
        var (_, cursor) = await ReadAsync(mailbox, cursor: null);

        mailbox.LoseCursors();

        (await AskAsync(mailbox, new FolderCursor(mailbox.Inbox, cursor))).ShouldBe([new FolderAnswer.CursorLost()]);
    }

    [Fact]
    public async Task AFolderNoLongerThere_IsGone()
    {
        var mailbox = await OpenAsync();
        mailbox.AddFolder("Facturas", under: mailbox.Inbox);
        var folder = (await mailbox.Provider.FoldersAsync(CancellationToken.None)).Single(f => f.Name == "Facturas").Id;
        var (_, cursor) = await ReadAsync(mailbox, cursor: null, folder);

        mailbox.RemoveFolder(folder);

        (await AskAsync(mailbox, new FolderCursor(folder, null))).ShouldBe([new FolderAnswer.Gone()]);
        (await AskAsync(mailbox, new FolderCursor(folder, cursor))).ShouldBe([new FolderAnswer.Gone()]);
    }

    // Each for itself, in the order asked: one that is gone or lost keeps nothing from the others.
    [Fact]
    public async Task SeveralFolders_AreAskedAtOnce()
    {
        var mailbox = await OpenAsync();
        mailbox.AddFolder("Facturas", under: mailbox.Inbox);
        var folder = (await mailbox.Provider.FoldersAsync(CancellationToken.None)).Single(f => f.Name == "Facturas").Id;
        var id = mailbox.Receive("one", _noon);
        var (_, lost) = await ReadAsync(mailbox, cursor: null);
        mailbox.LoseCursors();
        mailbox.RemoveFolder(folder);

        var answers = await AskAsync(
            mailbox, new FolderCursor(folder, null), new FolderCursor(mailbox.Inbox, null), new FolderCursor(mailbox.Inbox, lost),
            new FolderCursor(mailbox.Archive, null));

        answers.Count.ShouldBe(4);
        answers[0].ShouldBeOfType<FolderAnswer.Gone>();
        answers[1].ShouldBeOfType<FolderAnswer.Changed>().Changes.Messages.ShouldHaveSingleItem().Id.ShouldBe(id);
        answers[2].ShouldBeOfType<FolderAnswer.CursorLost>();
        answers[3].ShouldBeOfType<FolderAnswer.Changed>().Changes.Messages.ShouldBeEmpty();
        (await mailbox.Provider.ChangesAsync([], CancellationToken.None)).ShouldBeEmpty();
    }

    // One it was told of and is no longer there keeps nothing from the others.
    [Fact]
    public async Task WhatMessagesSay_IsReadInTheOrderAsked_AndMarksNoneRead()
    {
        var mailbox = await OpenAsync();
        var plain = mailbox.Receive("plain", _noon, text: "Hola,\r\nnos vemos <mañana>");
        var html = mailbox.Receive("html", _noon, html: "<p>Hola</p>");
        var gone = mailbox.Receive("gone", _noon, text: "adiós");
        mailbox.Erase(gone);

        var bodies = await mailbox.Provider.BodiesAsync([html, gone, plain], CancellationToken.None);

        bodies.Count.ShouldBe(3);
        bodies[1].ShouldBeNull();
        (bodies[0]!.Id, bodies[0]!.IsHtml, bodies[0]!.Content).ShouldBe((html, true, "<p>Hola</p>"));
        (bodies[2]!.Id, bodies[2]!.IsHtml, bodies[2]!.Content).ShouldBe((plain, false, "Hola,\r\nnos vemos <mañana>"));
        bodies[0]!.MessageId.ShouldNotBeNullOrEmpty();
        bodies[0]!.MessageId.ShouldNotBe(bodies[2]!.MessageId);
        (mailbox.IsRead(plain), mailbox.IsRead(html)).ShouldBe((false, false));
        (await mailbox.Provider.BodiesAsync([gone], CancellationToken.None)).ShouldBe([null]);
        (await mailbox.Provider.BodiesAsync([], CancellationToken.None)).ShouldBeEmpty();
    }

    // The same list with the message and by itself, in an order that stays; each opened by what the list says of it.
    [Fact]
    public async Task WhatCameAttached_IsNamed_AndOpened()
    {
        var mailbox = await OpenAsync();
        var bytes = Enumerable.Range(0, 100_000).Select(n => (byte)(n % 251)).ToArray();
        var id = mailbox.Receive("Tu factura", _noon, text: "Hola", files:
        [
            new ProviderFile("factura.pdf", bytes), new ProviderFile("factura.pdf", [1, 0, 2]),
            new ProviderFile("logo.png", [3], IsInline: true), new ProviderFile("Otro", null, Subject: "Dentro", Text: "<p>de dentro</p>")
        ]);

        var attachments = await mailbox.Provider.AttachmentsAsync(id, CancellationToken.None);

        attachments.ShouldNotBeNull();
        attachments.Select(a => (a.Name, a.Kind, a.IsInline)).ShouldBe(
        [
            ("factura.pdf", MailAttachmentKind.File, false), ("factura.pdf", MailAttachmentKind.File, false),
            ("logo.png", MailAttachmentKind.File, true), ("Otro", MailAttachmentKind.Message, false)
        ]);
        attachments[0].Size.ShouldBeInRange(100_000, 101_000);
        (await mailbox.Provider.BodiesAsync([id], CancellationToken.None))[0]!.Attachments.ShouldBe(attachments);
        (await contentAsync(attachments[0])).ShouldBeOfType<AttachmentContent.File>().Bytes.ShouldBe(bytes);
        (await contentAsync(attachments[1])).ShouldBeOfType<AttachmentContent.File>().Bytes.ShouldBe([1, 0, 2]);
        var within = (await contentAsync(attachments[3])).ShouldBeOfType<AttachmentContent.Message>();
        (within.Envelope.Subject, within.Body.Content, within.Body.IsHtml).ShouldBe(("Dentro", "<p>de dentro</p>", true));

        mailbox.Erase(id);
        (await mailbox.Provider.AttachmentsAsync(id, CancellationToken.None)).ShouldBeNull();
        (await contentAsync(attachments[0])).ShouldBeNull();

        Task<AttachmentContent?> contentAsync(MailAttachment one) => mailbox.Provider.OpenAsync(id, one, CancellationToken.None);
    }

    // Newest first, each message once; a word is found by how it begins, whatever its case and accents, and one that means
    // something to a search is only a word.
    [Theory]
    [InlineData("fontanero", new[] { "second", "first" })]
    [InlineData("fontan", new[] { "third", "second", "first" })]
    [InlineData("FONTANERÍA", new[] { "third" })]
    [InlineData("fontanero naranja", new[] { "first" })]
    [InlineData("naranja fontanero", new[] { "first" })]
    [InlineData("AND", new string[0])]
    [InlineData("NOT fontanero", new string[0])]
    [InlineData("subject:fontanero", new string[0])]
    [InlineData("1.234,56", new[] { "second" })]
    [InlineData("a\"b", new string[0])]
    [InlineData("a\\b", new string[0])]
    [InlineData("grifo", new[] { "third" })]
    public async Task ASearch_FindsTheMessagesThatHoldEveryWord(string words, string[] found)
    {
        var mailbox = await OpenAsync();
        mailbox.Receive("first", _noon.AddHours(-3), text: "el fontanero trae una naranja");
        mailbox.Receive("second", _noon.AddHours(-2), text: "el fontanero pide 1.234,56 euros");
        mailbox.Receive("third", _noon.AddHours(-1), text: "fontaneria", files: [new ProviderFile("precios.csv", "grifo;12"u8.ToArray())]);

        var answer = await mailbox.Provider.SearchAsync(words.Split(' '), [], CancellationToken.None);

        var subjects = (await ReadAsync(mailbox, cursor: null)).Pages.SelectMany(p => p.Messages).ToDictionary(m => m.Id, m => m.Subject!);
        answer.Ids.Select(id => subjects[id]).ShouldBe(found);
        answer.IsCut.ShouldBeFalse();
    }

    // One that went meanwhile holds nothing, and keeps nothing from the others.
    [Fact]
    public async Task ASearchHeldToFolders_AnswersFromThoseAlone()
    {
        var mailbox = await OpenAsync();
        mailbox.AddFolder("Facturas", under: mailbox.Inbox);
        var folder = (await mailbox.Provider.FoldersAsync(CancellationToken.None)).Single(f => f.Name == "Facturas").Id;
        var kept = mailbox.Receive("one", _noon, text: "fontanero");
        var moved = mailbox.Receive("two", _noon.AddHours(-1), text: "fontanero");
        mailbox.Move(moved, mailbox.Archive);
        mailbox.RemoveFolder(folder);

        (await searchAsync(mailbox.Archive)).ShouldBe([moved]);
        (await searchAsync(folder)).ShouldBeEmpty();
        (await searchAsync(folder, mailbox.Inbox, mailbox.Archive)).ShouldBe([kept, moved], ignoreOrder: true);

        async Task<IReadOnlyList<string>> searchAsync(params string[] folders) =>
            (await mailbox.Provider.SearchAsync(["fontanero"], folders, CancellationToken.None)).Ids;
    }

    [Fact]
    public async Task ASearchThatStopsShort_SaysSo()
    {
        var mailbox = await OpenAsync();
        var ids = Enumerable.Range(0, 1_200).Select(n => mailbox.Receive($"n {n}", _noon.AddMinutes(-n), text: "fontanero")).ToList();

        var found = await mailbox.Provider.SearchAsync(["fontanero"], [], CancellationToken.None);

        found.IsCut.ShouldBeTrue();
        found.Ids.ShouldBe(ids.Take(found.Ids.Count));
    }

    [Fact]
    public async Task ASignInThatEnded_IsRefused_AndAnOutageIsNot()
    {
        var mailbox = await OpenAsync();
        mailbox.GoesAway();
        await Should.ThrowAsync<MailUnavailableException>(() => mailbox.Provider.FoldersAsync(CancellationToken.None));

        mailbox = await OpenAsync();
        mailbox.SignInEnds();
        (await Should.ThrowAsync<MailboxRefusedException>(() => mailbox.Provider.FoldersAsync(CancellationToken.None)))
            .Reason.ShouldBe(MailboxRefusal.Ended);
    }

    private static Task<IReadOnlyList<FolderAnswer>> AskAsync(IMailbox mailbox, params FolderCursor[] asked) =>
        mailbox.Provider.ChangesAsync(asked, CancellationToken.None);

    private static async Task<(IReadOnlyList<MailChanges> Pages, string Cursor)> ReadAsync(
        IMailbox mailbox, string? cursor, string? folder = null)
    {
        var pages = new List<MailChanges>();
        do
        {
            var answer = (await AskAsync(mailbox, new FolderCursor(folder ?? mailbox.Inbox, cursor))).ShouldHaveSingleItem();
            pages.Add(answer.ShouldBeOfType<FolderAnswer.Changed>().Changes);
            cursor = pages[^1].Cursor;
        } while (pages[^1].More);

        return (pages, cursor);
    }
}