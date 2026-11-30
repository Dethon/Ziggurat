namespace Infrastructure.Agents;

// The opening of a tunnel that an endpoint is bound to, as whoever calls through it needs to know it: the
// connection may drop and be carried on, under the same opening and generation, any number of times
// before it closes (McpServerEndpoint.Offline).
public interface ITunnelOpening
{
    // Whether it has a connection now. One that does not may still be carried on.
    bool IsConnected { get; }

    // How often it has been carried on.
    long Resumes { get; }

    // True once it is connected, at once if it is. False once it has closed, when it never will be.
    Task<bool> ConnectedAsync(CancellationToken ct);

    // Completes once it is not connected, at once if it is not.
    Task DroppedAsync(CancellationToken ct);
}