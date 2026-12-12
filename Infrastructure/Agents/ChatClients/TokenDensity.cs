using Microsoft.Extensions.AI;

namespace Infrastructure.Agents.ChatClients;

// What a model was last seen to count for one estimated token (MessageTruncator.Truncate), message by
// message: a count speaks only for the messages in the request it was made on, and one cut from that
// request keeps what it last counted for. Held as one number, the count of what was left made what had
// been cut look as light, so the next request took it back in, and the one after cut it again (prod,
// 2026-12-12). A message no count has covered takes the latest.
//
// Messages are told apart by their place, since a conversation is only added to and each send builds
// its messages anew.
internal sealed record TokenDensity(double Latest, IReadOnlyList<double?> Counted)
{
    public static TokenDensity AsEstimated { get; } = new(1, []);

    public double Of(int place) => Counted.ElementAtOrDefault(place) ?? Latest;

    // `weighed` is the estimate already multiplied by these densities, so the model's own count over it
    // corrects them rather than replacing them. A count of nothing says nothing.
    public TokenDensity CountedAs(
        long counted, int weighed, IReadOnlyList<ChatMessage> messages, IReadOnlyList<ChatMessage> sent)
    {
        if (weighed <= 0 || counted <= 0)
        {
            return this;
        }

        var correction = (double)counted / weighed;
        var inRequest = sent.ToHashSet<ChatMessage>(ReferenceEqualityComparer.Instance);
        return new TokenDensity(
            Latest * correction,
            messages
                .Select((message, place) => inRequest.Contains(message)
                    ? Of(place) * correction
                    : Counted.ElementAtOrDefault(place))
                .ToList());
    }
}