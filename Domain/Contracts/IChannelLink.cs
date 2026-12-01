namespace Domain.Contracts;

// The way to a channel whose connection can drop and come back with everything that was going over it: a
// household's own server's, on its tunnel. Nothing waits here for a channel to come back, since who
// would wait is what differs: whoever has something else to see to watches for the drop instead.
public interface IChannelLink
{
    // Whether it has a connection now. One that does not may still come back.
    bool IsConnected { get; }

    // Completes once it is not connected, at once if it is not.
    Task DroppedAsync(CancellationToken ct);
}