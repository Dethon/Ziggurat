namespace WebChat.Client.Contracts;

// Where the page keeps what it last showed, on the device, by key. A device that refuses storage (a
// private window) keeps nothing: a read answers null and a write is dropped, never an error.
public interface ILastVisitStorage
{
    ValueTask<string?> ReadAsync(string key);

    ValueTask WriteAsync(string key, string json);

    // From now on the screen of this space is kept as the page is left, to be painted the moment the
    // app is opened again, before its runtime is up.
    ValueTask KeepScreenOfAsync(string slug);

    // The app has drawn what it restored, so a screen painted over it goes.
    ValueTask HandOverAsync();

    // Everything, whoever's it was.
    ValueTask ClearAsync();
}