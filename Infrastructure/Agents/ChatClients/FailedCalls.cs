using Domain.DTOs.Metrics;

namespace Infrastructure.Agents.ChatClients;

// One turn's failed calls that no later call of the same tool has followed yet, so a call can say which failure it
// follows (ToolCallEvent.RetryOf). The calls of one message run at once and were written before any was answered, so
// only one of a later round follows, and each failure is followed once.
internal sealed class FailedCalls
{
    // Past these a call of the same tool is taken to be about something else: a look around, then the call again.
    private const int Rounds = 3;

    private readonly Lock _gate = new();
    private readonly List<(string Tool, int Round, FailedToolCall Failure)> _open = [];

    public void Add(string tool, int round, FailedToolCall failure)
    {
        lock (_gate)
        {
            _open.Add((tool, round, failure));
        }
    }

    public FailedToolCall? Followed(string tool, int round)
    {
        lock (_gate)
        {
            var at = _open.FindIndex(open => open.Tool == tool && open.Round < round && round - open.Round <= Rounds);
            if (at < 0)
            {
                return null;
            }

            var failure = _open[at].Failure;
            _open.RemoveAt(at);
            return failure;
        }
    }
}