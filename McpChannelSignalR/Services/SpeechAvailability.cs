using System.Collections.Concurrent;
using Domain.Contracts;

namespace McpChannelSignalR.Services;

// Whether a household has speech, as its pages ask: every page asks as it opens and whenever it is
// live again, and the answer is a request down the household's tunnel, so one answer serves them
// all for a while. Short enough that a voice server started a moment ago is offered on the next
// look, and one that went away is not offered for long. While nobody can tell, a page has what the
// household last had, or its controls where nothing is known yet, and the next one asks again.
public sealed class SpeechAvailability(IHouseholdSpeech speech, TimeProvider time)
{
    public static readonly TimeSpan KeptFor = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, Known> _known = new();

    public async Task<bool> ForAsync(string? household, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(household))
        {
            return false;
        }

        var now = time.GetUtcNow();
        var isKnown = _known.TryGetValue(household, out var known);
        if (isKnown && now - known.At < KeptFor)
        {
            return known.Has;
        }

        if (await speech.IsAvailableAsync(household, ct) is not { } has)
        {
            return !isKnown || known.Has;
        }

        _known[household] = new Known(has, now);
        return has;
    }

    private readonly record struct Known(bool Has, DateTimeOffset At);
}