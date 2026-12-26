using Domain.Speech;

namespace WebChat.Client.State.VoiceMode;

// What of a streaming reply is ready to be said. The page is handed the whole text of a message each time it
// grows, and of every message so far when a reply is taken up after an interruption; this remembers how far it
// has spoken of each and hands back each new sentence run once. Runs rather than sentences, for the reason a
// satellite's are (SentenceSplitter): every run is its own request to speak, with a seam between it and the next.
public sealed class ReplyNarration(int firstMinChars, int minChars, int maxChars = 1500)
{
    private readonly List<Message> _messages = [];
    private Message? _writing;

    public bool SpokeAny { get; private set; }

    public IReadOnlyList<string> Heard(string? messageId, string content, bool hasTools = false)
    {
        var known = Find(messageId, content);
        var message = known ?? Begin(messageId);
        var toolsBegan = hasTools && !message.HasTools;

        // Told again and no further along: the message being written is not over for it.
        if (known is not null && !toolsBegan && content.Length <= message.Seen.Length)
        {
            return [];
        }

        // Another message begun: what was left of the one before is whole now.
        var before = ReferenceEquals(message, _writing) ? [] : RestOf(_writing);
        _writing = message;
        message.Seen = content.Length > message.Seen.Length ? content : message.Seen;
        message.HasTools |= hasTools;

        // Text beside a tool call is all there will be until the tools answer.
        if (toolsBegan)
        {
            return [.. before, .. RestOf(message)];
        }

        if (!SentenceSplitter.TryTake(
                message.Seen[message.SpokenUpTo..], SpokeAny ? minChars : firstMinChars, out var run, out var remainder))
        {
            return before;
        }

        message.SpokenUpTo = message.Seen.Length - remainder.Length;
        return [.. before, .. Said(run)];
    }

    public IReadOnlyList<string> Ended() => RestOf(_writing);

    // A message is known by its id. One written before its id was told goes on under it, and one that never has
    // any goes on as long as its text does.
    private Message? Find(string? messageId, string content)
    {
        var known = messageId is null ? null : _messages.Find(message => message.Id == messageId);
        if (known is null && _writing is { Id: null } unnamed && content.StartsWith(unnamed.Seen, StringComparison.Ordinal))
        {
            unnamed.Id = messageId;
            return unnamed;
        }

        return known;
    }

    private Message Begin(string? messageId)
    {
        var begun = new Message { Id = messageId };
        _messages.Add(begun);
        return begun;
    }

    private IReadOnlyList<string> RestOf(Message? message)
    {
        if (message is null)
        {
            return [];
        }

        var rest = message.Seen[message.SpokenUpTo..].Trim();
        message.SpokenUpTo = message.Seen.Length;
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

    private sealed class Message
    {
        public string? Id { get; set; }

        public string Seen { get; set; } = "";

        public int SpokenUpTo { get; set; }

        public bool HasTools { get; set; }
    }
}