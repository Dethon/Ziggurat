using Domain.Contracts;
using Domain.DTOs.Mail;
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
        string Receive(string subject, DateTimeOffset at, string text = "", string html = "");
        bool IsRead(string id);
        void MarkRead(string id);
        void Move(string id, string folder);
        void Erase(string id);
        void LoseCursors();
        void AddFolder(string name, string under);
        void RemoveFolder(string id);
        void SignInEnds();
        void GoesAway();
    }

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