using System.ClientModel;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Infrastructure.Agents.ChatClients;

// A request a provider refused as longer than the model holds, with what it counted and where it
// stops. Read off Anthropic's wording as OpenRouter passed it on prod (2026-12-07): "prompt is too
// long: 1004256 tokens > 1000000 maximum". No other provider's refusal has been seen, so none is
// guessed at: theirs stays the failure it was until its words are known.
internal sealed partial record ContextOverflow(long CountedTokens, int MaxTokens)
{
    public static ContextOverflow? TryRead(ClientResultException ex) =>
        ex.Status == 400
        && TooLong().Match(ex.Message) is { Success: true } match
        && long.TryParse(match.Groups["counted"].Value, CultureInfo.InvariantCulture, out var counted)
        && int.TryParse(match.Groups["max"].Value, CultureInfo.InvariantCulture, out var max)
            ? new ContextOverflow(counted, max)
            : null;

    [GeneratedRegex(@"prompt is too long: (?<counted>\d+) tokens > (?<max>\d+) maximum")]
    private static partial Regex TooLong();
}