using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Mail;

namespace Domain.Tools.Mail.Reading;

// Opens messages at whoever keeps them, for one read and in memory alone: nothing of a text or a file is kept. Throws what a
// provider throws (IMailProvider).
public sealed class MailReader(IMailIndex index, IMailProviders providers, IMailHtml html, TimeProvider clock)
{
    // A conversation of a machine's own can run to thousands. The newest are what is asked about; where the message itself
    // is older, those from shortly before it on.
    private const int MostOfAThread = 50;
    private const int BeforeIt = 10;

    // A reply quotes the ones just before it, and they what came before them.
    private const int MostQuoted = 5;

    // A directory's listing is followed by a question about each file in it. What came with a message stays as it is; what
    // is put into a draft does not, and is asked for each time.
    private static readonly TimeSpan _namesKept = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<(string Mailbox, int Number), (IReadOnlyList<AttachedFile> Files, DateTimeOffset Until)> _attached = new();

    // Each as its own file tells it, without what it quotes of earlier ones. One that is not there any more is left out.
    public async Task<IReadOnlyList<ReadMessage>> MessagesAsync(
        Account owner, IndexedMailbox mailbox, IReadOnlyList<IndexedMessage> messages, CancellationToken ct)
    {
        var read = await OpenAsync(owner, mailbox, messages, ct);
        var before = await Task.WhenAll(read.Select(async one =>
            QuotedHistory.IsIn(one.Text.Text) ? await JustBeforeAsync(owner, mailbox, one.It, ct) : []));
        var others = await OpenAsync(owner, mailbox,
            [.. before.SelectMany(some => some).DistinctBy(other => other.Number).ExceptBy(read.Select(one => one.It.Number), other => other.Number)], ct);
        var opened = read.Concat(others).ToDictionary(one => one.It.Number);
        return
        [
            .. read.Zip(before, (one, quotable) => quotable.Count == 0
                ? one
                : Folded(one, [.. quotable.Select(other => opened.GetValueOrDefault(other.Number)).OfType<ReadMessage>()],
                    "thread.md beside this holds each one whole"))
        ];
    }

    private async Task<IReadOnlyList<IndexedMessage>> JustBeforeAsync(
        Account owner, IndexedMailbox mailbox, IndexedMessage message, CancellationToken ct) =>
    [
        .. (await ThreadOfAsync(owner, mailbox, message, ct))
            .TakeWhile(other => other.Number != message.Number)
            .Where(other => other.ReceivedAt <= message.ReceivedAt)
            .TakeLast(MostQuoted)
    ];

    // Oldest first, each once: one sent to oneself, or to a list one is on, is in two folders.
    public async Task<ReadThread> ThreadAsync(Account owner, IndexedMailbox mailbox, IndexedMessage message, CancellationToken ct)
    {
        var thread = await ThreadOfAsync(owner, mailbox, message, ct);
        var at = thread.Index().FirstOrDefault(other => other.Item.Number == message.Number, (Index: thread.Count, Item: message)).Index;
        var from = Math.Clamp(at - BeforeIt, 0, Math.Max(0, thread.Count - MostOfAThread));
        var read = (await OpenAsync(owner, mailbox, [.. thread.Skip(from).Take(MostOfAThread)], ct))
            .GroupBy(one => one.MessageId)
            .Select(copies => copies.FirstOrDefault(copy => copy.It.Number == message.Number) ?? copies.First())
            .ToList();
        return new ReadThread(
            [.. read.Select((one, i) => Folded(one, read[..i], "they are above"))],
            Older: from, Newer: Math.Max(0, thread.Count - from - MostOfAThread));
    }

    // Each as it is, with what it quotes.
    private async Task<IReadOnlyList<ReadMessage>> OpenAsync(
        Account owner, IndexedMailbox mailbox, IReadOnlyList<IndexedMessage> messages, CancellationToken ct)
    {
        if (messages.Count == 0)
        {
            return [];
        }

        var bodies = await ProviderOf(owner, mailbox).BodiesAsync([.. messages.Select(message => message.ProviderId)], ct);
        return
        [
            .. messages.Zip(bodies)
                .Where(pair => pair.Second is not null)
                .Select(pair => new ReadMessage(
                    pair.First, MessageText.Of(pair.Second!, pair.First.Subject, html),
                    pair.Second!.MessageId is { Length: > 0 } id ? id : pair.First.ProviderId,
                    Keep(mailbox, pair.First, pair.Second!.Attachments)))
        ];
    }

    // What came attached, by the names it is asked for; null where the message is not there any more.
    public async Task<IReadOnlyList<AttachedFile>?> AttachedAsync(
        Account owner, IndexedMailbox mailbox, IndexedMessage message, CancellationToken ct) =>
        _attached.TryGetValue((mailbox.Id, message.Number), out var kept) && clock.GetUtcNow() < kept.Until ? kept.Files
        : await ProviderOf(owner, mailbox).AttachmentsAsync(message.ProviderId, ct) is { } attachments ? Keep(mailbox, message, attachments)
        : null;

    // Null where it is not there any more, or is only a link.
    public async Task<byte[]?> FileAsync(
        Account owner, IndexedMailbox mailbox, IndexedMessage message, AttachedFile file, TimeZoneInfo zone, CancellationToken ct) =>
        await ProviderOf(owner, mailbox).OpenAsync(message.ProviderId, file.It, ct) switch
        {
            AttachmentContent.File content => content.Bytes,
            AttachmentContent.Message content => MailPages.AttachedMessage(
                message, content.Envelope, MessageText.Of(content.Body, MessageText.Line(content.Envelope.Subject ?? ""), html), zone),
            _ => null
        };

    // The messages in these folders, or anywhere in the mailbox where none is named, that hold every word, newest first.
    public async Task<FoundMail> SearchAsync(
        Account owner, IndexedMailbox mailbox, IReadOnlyList<string> words, IReadOnlyList<IndexedFolder> folders, CancellationToken ct)
    {
        var found = await ProviderOf(owner, mailbox).SearchAsync(words, [.. folders.Select(folder => folder.ProviderId)], ct);
        var known = await index.FindAsync(owner, mailbox.Id, found.Ids, ct);
        return new FoundMail(known, found.Ids.Count, found.IsCut);
    }

    private IMailProvider ProviderOf(Account owner, IndexedMailbox mailbox) =>
        providers.Open(new LinkedMailbox(mailbox.Id, owner.TenantId, owner.UserId, mailbox.Provider, mailbox.Address));

    private IReadOnlyList<AttachedFile> Keep(IndexedMailbox mailbox, IndexedMessage message, IReadOnlyList<MailAttachment> attachments)
    {
        var files = MailNames.Attached(attachments);
        var now = clock.GetUtcNow();
        _attached.Where(kept => kept.Value.Until <= now).ToList().ForEach(kept => _attached.TryRemove(kept));
        if (!message.IsDraft)
        {
            _attached[(mailbox.Id, message.Number)] = (files, now + _namesKept);
        }

        return files;
    }

    private async Task<IReadOnlyList<IndexedMessage>> ThreadOfAsync(
        Account owner, IndexedMailbox mailbox, IndexedMessage message, CancellationToken ct) =>
        message.ThreadId.Length > 0 ? await index.ThreadAsync(owner, mailbox.Id, message.ThreadId, ct)
        : message.IsDraft ? []
        : [message];

    private static ReadMessage Folded(ReadMessage read, IReadOnlyList<ReadMessage> earlier, string where) => read with
    {
        Text = read.Text with
        {
            Text = QuotedHistory.Fold(
                read.Text.Text, [.. earlier.Where(other => other.MessageId != read.MessageId).Select(other => other.Text.Text)], where)
        }
    };
}

public sealed record ReadMessage(IndexedMessage It, MessageText Text, string MessageId, IReadOnlyList<AttachedFile> Attached)
{
    public override string ToString() => $"{nameof(ReadMessage)} {{ Number = {It.Number} }}";
}

// Older and Newer are how many of the conversation were not opened, before and after those that were.
public sealed record ReadThread(IReadOnlyList<ReadMessage> Messages, int Older, int Newer);

// Messages are those the index knows of the Total its provider answered. IsCut: the provider stopped at a number of its own.
public sealed record FoundMail(IReadOnlyList<IndexedMessage> Messages, int Total, bool IsCut);