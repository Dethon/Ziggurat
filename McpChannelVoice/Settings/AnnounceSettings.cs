namespace McpChannelVoice.Settings;

public record AnnounceSettings
{
    public bool Enabled { get; init; } = true;
    public string Token { get; init; } = "";
    public bool BindToLoopbackOnly { get; init; }
    public const int DefaultQueueMaxDepth = 8;
    public int QueueMaxDepth { get; init; } = DefaultQueueMaxDepth;
    public int MaxTextLength { get; init; } = 50000;
    public EscalationSettings Escalation { get; init; } = new();
}

public record EscalationSettings
{
    // HA webhook POSTed when an ALARM caps out unacknowledged or fires with every target offline
    // (rounds=0). Timers never escalate. Null/empty disables escalation.
    public string? WebhookUrl { get; init; }
}