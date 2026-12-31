using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Mail;

namespace Domain.Tools.Mail.Reading;

// Opens messages at whoever keeps them, for one read and in memory alone: nothing of a text is kept. Throws what a
// provider throws (IMailProvider).
public sealed class MailReader(IMailIndex index, IMailProviders providers, IMailHtml html)
{
    // A conversation of a machine's own can run to thousands. The newest are what is asked about; where the message itself
    // is older, those from shortly before it on.
    private const int MostOfAThread = 50;
    private const int BeforeIt = 10;

    // A reply quotes the ones just before it, and they what came before them.
    private const int MostQuoted = 5;

    // Null where the message is not there any more.
    public async Task<ReadMessage?> MessageAsync(Account owner, IndexedMailbox mailbox, IndexedMessage message, CancellationToken ct)
    {
        if ((await OpenAsync(owner, mailbox, [message], ct)) is not [var read])
        {
            return null;
        }

        if (!QuotedHistory.IsIn(read.Text.Text))
        {
            return read;
        }

        var earlier = (await ThreadOfAsync(owner, mailbox, message, ct))
            .TakeWhile(other => other.Number != message.Number)
            .Where(other => other.ReceivedAt <= message.ReceivedAt)
            .TakeLast(MostQuoted)
            .ToList();
        return Folded(read, await OpenAsync(owner, mailbox, earlier, ct), "thread.md beside this holds each one whole");
    }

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

    private async Task<IReadOnlyList<IndexedMessage>> ThreadOfAsync(
        Account owner, IndexedMailbox mailbox, IndexedMessage message, CancellationToken ct) =>
        message.ThreadId.Length > 0 ? await index.ThreadAsync(owner, mailbox.Id, message.ThreadId, ct)
        : message.IsDraft ? []
        : [message];

    // One that went meanwhile is left out.
    private async Task<IReadOnlyList<ReadMessage>> OpenAsync(
        Account owner, IndexedMailbox mailbox, IReadOnlyList<IndexedMessage> messages, CancellationToken ct)
    {
        if (messages.Count == 0)
        {
            return [];
        }

        var provider = providers.Open(new LinkedMailbox(mailbox.Id, owner.TenantId, owner.UserId, mailbox.Provider, mailbox.Address));
        var bodies = await provider.BodiesAsync([.. messages.Select(message => message.ProviderId)], ct);
        return
        [
            .. messages.Zip(bodies)
                .Where(pair => pair.Second is not null)
                .Select(pair => new ReadMessage(
                    pair.First, MessageText.Of(pair.Second!, pair.First.Subject, html),
                    pair.Second!.MessageId is { Length: > 0 } id ? id : pair.First.ProviderId))
        ];
    }

    private static ReadMessage Folded(ReadMessage read, IReadOnlyList<ReadMessage> earlier, string where) => read with
    {
        Text = read.Text with
        {
            Text = QuotedHistory.Fold(
                read.Text.Text, [.. earlier.Where(other => other.MessageId != read.MessageId).Select(other => other.Text.Text)], where)
        }
    };
}

public sealed record ReadMessage(IndexedMessage It, MessageText Text, string MessageId)
{
    public override string ToString() => $"{nameof(ReadMessage)} {{ Number = {It.Number} }}";
}

// Older and Newer are how many of the conversation were not opened, before and after those that were.
public sealed record ReadThread(IReadOnlyList<ReadMessage> Messages, int Older, int Newer);