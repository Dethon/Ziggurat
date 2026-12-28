namespace WebChat.Client.Contracts;

public interface IHubEventBinder
{
    // Disposing of what it answers unbinds that connection, and no other: several may be bound at once,
    // while they race to become the live one.
    IDisposable Bind(IChatHubConnection connection);
}