using ModelContextProtocol.Client;

namespace Infrastructure.Clients.Channels;

// A channel client, and the replies on their way through it (McpChannelConnection.BeginReply).
internal sealed class ChannelReplies(McpClient client)
{
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _sending;
    private bool _replaced;
    private bool _closed;

    public McpClient Client => client;

    // Completes once another client has taken its place and none is on its way; no reply begins after,
    // in the same step.
    public Task Done => _done.Task;

    public bool TryBegin()
    {
        lock (_gate)
        {
            if (_closed)
            {
                return false;
            }

            _sending++;
            return true;
        }
    }

    public void End()
    {
        lock (_gate)
        {
            _sending--;
            CloseOnceDone();
        }
    }

    public void Replaced()
    {
        lock (_gate)
        {
            _replaced = true;
            CloseOnceDone();
        }
    }

    public void Close()
    {
        lock (_gate)
        {
            _closed = true;
        }
    }

    private void CloseOnceDone()
    {
        if (_replaced && _sending == 0)
        {
            _closed = true;
            _done.TrySetResult();
        }
    }
}