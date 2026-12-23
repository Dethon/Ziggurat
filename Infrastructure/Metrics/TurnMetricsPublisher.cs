using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;

namespace Infrastructure.Metrics;

// Bills a request made for a turn to who the turn is for, and to the built app that asked it, where no
// message of the request says so: a message that names its sender is read to the model with the name in it.
public sealed class TurnMetricsPublisher(IMetricsPublisher inner, ConversationContext turn, string? appId) : IMetricsPublisher
{
    public void Publish(MetricEvent metricEvent) => inner.Publish(metricEvent is TokenUsageEvent usage
        ? usage with
        {
            Sender = turn.UserId,
            UserId = turn.Principal?.Account?.UserId,
            Channel = turn.Origin.ChannelId,
            AppId = appId
        }
        : metricEvent);
}