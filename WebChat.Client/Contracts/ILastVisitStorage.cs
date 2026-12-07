namespace WebChat.Client.Contracts;

// Where the page keeps what it last showed, on the device, by key. A device that refuses storage (a
// private window) keeps nothing: a read answers null and a write is dropped, never an error.
public interface ILastVisitStorage
{
    ValueTask<string?> ReadAsync(string key);

    ValueTask WriteAsync(string key, string json);

    // Everything, whoever's it was.
    ValueTask ClearAsync();
}