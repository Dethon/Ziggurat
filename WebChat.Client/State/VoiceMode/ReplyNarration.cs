using Domain.Speech;

namespace WebChat.Client.State.VoiceMode;

// What of a streaming reply is ready to be said. The page is handed the whole text of the current
// message each time it grows; this remembers how far it has spoken and hands back each new sentence
// run once. Runs rather than sentences, for the reason a satellite's are (SentenceSplitter): every
// run is its own request to speak, with a seam between it and the next.
public sealed class ReplyNarration(int firstMinChars, int minChars, int maxChars = 1500)
{
    private string? _messageId;
    private string _seen = "";
    private int _spokenUpTo;

    public bool SpokeAny { get; private set; }

    public IReadOnlyList<string> Heard(string? messageId, string content, bool toolsBegan = false)
    {
        // A new message, or the same one starting over after the page closed off its bubble: what
        // was left of the old text is whole now.
        var startsOver = (messageId is not null && _messageId is not null && messageId != _messageId)
                         || !content.StartsWith(_seen, StringComparison.Ordinal);
        var before = startsOver ? Rest() : [];
        if (startsOver)
        {
            _spokenUpTo = 0;
        }

        _messageId = messageId ?? _messageId;
        _seen = content;

        // Text beside a tool call is all there will be until the tools answer.
        if (toolsBegan)
        {
            return [.. before, .. Rest()];
        }

        if (!SentenceSplitter.TryTake(content[_spokenUpTo..], SpokeAny ? minChars : firstMinChars, out var run, out var remainder))
        {
            return before;
        }

        _spokenUpTo = content.Length - remainder.Length;
        return [.. before, .. Said(run)];
    }

    public IReadOnlyList<string> Ended() => Rest();

    private IReadOnlyList<string> Rest()
    {
        var rest = _seen[_spokenUpTo..].Trim();
        _spokenUpTo = _seen.Length;
        return rest.Length == 0 ? [] : Said(rest);
    }

    private IReadOnlyList<string> Said(string run)
    {
        SpokeAny = true;
        return [.. Within(run)];
    }

    private IEnumerable<string> Within(string run)
    {
        while (run.Length > maxChars)
        {
            var space = run.LastIndexOf(' ', maxChars - 1);
            var cut = space > 0 ? space : maxChars;
            yield return run[..cut].TrimEnd();
            run = run[cut..].TrimStart();
        }

        if (run.Length > 0)
        {
            yield return run;
        }
    }
}