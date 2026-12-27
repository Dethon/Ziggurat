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
    // HA webhook POSTed once for an ALARM nobody stopped for three minutes, or by its end where that is
    // sooner, and for one that fires with every target offline (rounds=0). Timers never escalate.
    // Null/empty disables escalation.
    public string? WebhookUrl { get; init; }
}