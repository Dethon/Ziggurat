using WebChat.Client.Contracts;

namespace Tests.Unit.WebChat.Client.Fixtures;

public sealed class FakeLastVisitStorage : ILastVisitStorage
{
    public Dictionary<string, string> Kept { get; } = [];

    public int Clears { get; private set; }

    // Holds every read until it is set.
    public TaskCompletionSource? ReadGate { get; set; }

    public async ValueTask<string?> ReadAsync(string key)
    {
        if (ReadGate is { } gate)
        {
            await gate.Task;
        }

        lock (Kept)
        {
            return Kept.GetValueOrDefault(key);
        }
    }

    public ValueTask WriteAsync(string key, string json)
    {
        lock (Kept)
        {
            Kept[key] = json;
        }

        return ValueTask.CompletedTask;
    }

    public string? ScreenKeptOf { get; private set; }

    public int HandOvers { get; private set; }

    public ValueTask KeepScreenOfAsync(string slug)
    {
        ScreenKeptOf = slug;
        return ValueTask.CompletedTask;
    }

    public ValueTask HandOverAsync()
    {
        HandOvers++;
        return ValueTask.CompletedTask;
    }

    public ValueTask ClearAsync()
    {
        lock (Kept)
        {
            Kept.Clear();
            Clears++;
        }

        return ValueTask.CompletedTask;
    }
}