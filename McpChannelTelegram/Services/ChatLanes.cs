namespace McpChannelTelegram.Services;

// The messages a voice note holds up while it is read: its own chat's, handled in the order they were sent, while
// every other chat goes on. A chat has a lane for as long as something is in it.
internal sealed class ChatLanes(ILogger logger)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Bot, long Chat), Lane> _lanes = [];

    public bool IsBusy(string bot, long chatId)
    {
        lock (_gate)
        {
            return _lanes.ContainsKey((bot, chatId));
        }
    }

    // `handle` owns its own failures: nothing here can tell a sender to try again.
    public void Add(string bot, long chatId, Func<Task> handle)
    {
        lock (_gate)
        {
            if (_lanes.TryGetValue((bot, chatId), out var busy))
            {
                busy.Waiting.Enqueue(handle);
                return;
            }

            var lane = new Lane();
            lane.Waiting.Enqueue(handle);
            _lanes[(bot, chatId)] = lane;
            lane.Running = Task.Run(() => RunAsync((bot, chatId), lane));
        }
    }

    public Task AllOf(string bot)
    {
        lock (_gate)
        {
            return Task.WhenAll(_lanes.Where(entry => entry.Key.Bot == bot).Select(entry => entry.Value.Running));
        }
    }

    private async Task RunAsync((string, long) chat, Lane lane)
    {
        while (Next(chat, lane) is { } handle)
        {
            try
            {
                await handle();
            }
            catch (Exception ex)
            {
                // A lane it ended would hold its chat up for good, with whatever waits in it.
                logger.LogError(ex, "A message of chat {Chat} was lost in its lane", chat);
            }
        }
    }

    private Func<Task>? Next((string, long) chat, Lane lane)
    {
        lock (_gate)
        {
            if (lane.Waiting.TryDequeue(out var next))
            {
                return next;
            }

            _lanes.Remove(chat);
            return null;
        }
    }

    private sealed class Lane
    {
        public Queue<Func<Task>> Waiting { get; } = [];
        public Task Running { get; set; } = Task.CompletedTask;
    }
}