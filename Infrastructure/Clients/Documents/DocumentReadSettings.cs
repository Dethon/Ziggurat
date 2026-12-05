namespace Infrastructure.Clients.Documents;

// How large a PDF the model reads may be. One host's tunables (the agent's), so they live in its
// appsettings alone; how many reads run at once is videoReading's, the gate every read shares.
public sealed record DocumentReadSettings
{
    // The whole file goes in every request it stays in view for, so no larger than the pictures' and
    // clips' shared byte budget for a request (attachments.maxPictureBytesPerRequest), or it would be
    // out of view on the next send.
    public long MaxSourceBytes { get; init; } = 20L * 1024 * 1024;

    // No provider publishes a model's page limit; Anthropic's strictest is 100 pages a request, the
    // most a read may hold so it is never the reason a request fails.
    public int MaxPages { get; init; } = 100;

    public int TimeoutSeconds { get; init; } = 30;
}