namespace Domain.Contracts;

// Whether an HTML page an agent shows the person can be drawn in the chat as a visual, and the page as it is
// then kept. It answers what the person would see, never whether the page is safe: a chat draws whatever it
// is handed in a frame that runs no script and reaches nothing.
public interface IVisualReader
{
    VisualReading Read(ReadOnlyMemory<byte> page);
}

public abstract record VisualReading
{
    private VisualReading()
    {
    }

    // The page to keep: what was written, behind the stylesheet every visual starts from (VisualStylesheet).
    public sealed record Drawn(byte[] Page) : VisualReading;

    // Kept as it was written, a file to download; why, worded for the model.
    public sealed record AFile(string Reason) : VisualReading;
}