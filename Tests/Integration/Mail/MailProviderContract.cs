using Domain.Contracts;
using Domain.DTOs.Mail;
using Shouldly;

namespace Tests.Integration.Mail;

// What the mail server counts on from whoever keeps a mailbox. A provider is held to it by a subclass that opens one and
// changes it as its person would.
public abstract class MailProviderContract
{
    protected static readonly DateTimeOffset Noon = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    protected interface IMailbox
    {
        IMailProvider Provider { get; }
        string Inbox { get; }
        string Archive { get; }
        string Receive(string subject, DateTimeOffset at);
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
        var ids = Enumerable.Range(0, 25).Select(i => mailbox.Receive($"message {i}", Noon.AddHours(-i))).ToList();

        var (pages, _) = await ReadAsync(mailbox, cursor: null);

        pages.Count.ShouldBeGreaterThan(1);
        var read = pages.SelectMany(p => p.Messages).ToList();
        read.Select(m => m.Id).ShouldBe(ids);
        read.ShouldAllBe(m => m.IsWhole);
        var first = read[0];
        (first.Subject, first.ReceivedAt, first.IsRead, first.IsFlagged, first.IsDraft, first.HasAttachments, first.Importance)
            .ShouldBe(("message 0", Noon, false, false, false, false, MailImportance.Normal));
        first.From.ShouldBe(new MailAddress("Iberdrola", "Facturas@iberdrola.example"));
        first.To.ShouldBe([new MailAddress("Ana", "ana@outlook.example")]);
        first.Cc.ShouldBe([]);
        first.Categories.ShouldBe([]);
        first.ThreadId.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task FromTheLastCursor_OnlyWhatHappenedSinceIsRead()
    {
        var mailbox = await OpenAsync();
        var kept = mailbox.Receive("kept", Noon.AddHours(-3));
        var moved = mailbox.Receive("moved", Noon.AddHours(-2));
        var erased = mailbox.Receive("erased", Noon.AddHours(-1));
        var (_, inbox) = await ReadAsync(mailbox, cursor: null);
        var (_, archive) = await ReadAsync(mailbox, cursor: null, mailbox.Archive);

        mailbox.MarkRead(kept);
        mailbox.Move(moved, mailbox.Archive);
        mailbox.Erase(erased);
        var arrived = mailbox.Receive("new", Noon);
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

        await Should.ThrowAsync<MailCursorLostException>(
            () => mailbox.Provider.ChangesAsync(mailbox.Inbox, cursor, CancellationToken.None));
    }

    [Fact]
    public async Task AFolderNoLongerThere_IsGone()
    {
        var mailbox = await OpenAsync();
        mailbox.AddFolder("Facturas", under: mailbox.Inbox);
        var folder = (await mailbox.Provider.FoldersAsync(CancellationToken.None)).Single(f => f.Name == "Facturas").Id;
        var (_, cursor) = await ReadAsync(mailbox, cursor: null, folder);

        mailbox.RemoveFolder(folder);

        await Should.ThrowAsync<MailFolderGoneException>(() => mailbox.Provider.ChangesAsync(folder, null, CancellationToken.None));
        await Should.ThrowAsync<MailFolderGoneException>(() => mailbox.Provider.ChangesAsync(folder, cursor, CancellationToken.None));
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

    private static async Task<(IReadOnlyList<MailChanges> Pages, string Cursor)> ReadAsync(
        IMailbox mailbox, string? cursor, string? folder = null)
    {
        var pages = new List<MailChanges>();
        do
        {
            pages.Add(await mailbox.Provider.ChangesAsync(folder ?? mailbox.Inbox, cursor, CancellationToken.None));
            cursor = pages[^1].Cursor;
        } while (pages[^1].More);

        return (pages, cursor);
    }
}