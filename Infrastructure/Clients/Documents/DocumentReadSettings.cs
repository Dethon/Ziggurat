namespace Infrastructure.Clients.Documents;

// How large a PDF the model reads may be. One host's tunables (the agent's), so they live in its
// appsettings alone; how many reads run at once is videoReading's, the gate every read shares.
public sealed record DocumentReadSettings
{
    // The whole file goes in every request it stays in view for, so no larger than any vendor's byte
    // budget for a request (attachments.maxPictureBytesPerRequest and byVendor's), or it would be out of
    // view on the next send.
    public long MaxSourceBytes { get; init; } = 20L * 1024 * 1024;

    // The most any vendor's models are sent (attachments.byVendor): one whose own budget is smaller is
    // told the PDF is too long for it.
    public int MaxPages { get; init; } = 100;

    public int TimeoutSeconds { get; init; } = 30;
}