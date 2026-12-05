namespace Domain.Contracts;

// What a PDF the model reads is checked for before it is sent as it is: that it opens as one, and how
// many pages it has, which bounds it — no provider says how many pages a model takes, so the host's own
// ceiling stands for all of them. The bytes are the file's own; nothing is made of them. What reads
// them runs in the agent's own container.
public interface IDocumentReader
{
    // The largest file it reads, and the largest one read sent: the bytes go to the model whole.
    long MaxSourceBytes { get; }

    Task<DocumentReading> ReadAsync(ReadOnlyMemory<byte> pdf, CancellationToken ct);
}

public abstract record DocumentReading
{
    private DocumentReading()
    {
    }

    public sealed record Counted(int Pages) : DocumentReading;

    // Why it is not sent, worded for the model; its pages where they were counted.
    public sealed record Refused(string Reason, int? Pages = null) : DocumentReading;
}