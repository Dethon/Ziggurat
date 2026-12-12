using System.ClientModel;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Infrastructure.Agents.ChatClients;

// A request a provider refused as longer than the model holds, with what it counted and the most it
// takes. Read off the wordings OpenRouter passed on prod, and no other is guessed at: an unknown one
// stays the failure it was until its words are known.
//   Anthropic (2026-12-07): "prompt is too long: 1004256 tokens > 1000000 maximum"
//   Muse Ember (2026-12-12): "The input (985527 tokens) plus the requested output (65536 tokens)
//     exceeds the model's context window of 1048576 tokens." The output it keeps room for comes out
//     of the window, so the input has what is left.
internal sealed partial record ContextOverflow(long CountedTokens, int MaxTokens)
{
    public static ContextOverflow? TryRead(ClientResultException ex) =>
        ex.Status == 400
        && new[] { TooLong(), InputAndOutput() }
                .Select(wording => wording.Match(ex.Message))
                .FirstOrDefault(m => m.Success) is { } match
        && long.TryParse(match.Groups["counted"].Value, CultureInfo.InvariantCulture, out var counted)
        && int.TryParse(match.Groups["max"].Value, CultureInfo.InvariantCulture, out var max)
            ? new ContextOverflow(counted, max - ReservedIn(match))
            : null;

    private static int ReservedIn(Match match) =>
        int.TryParse(match.Groups["output"].Value, CultureInfo.InvariantCulture, out var output) ? output : 0;

    [GeneratedRegex(@"prompt is too long: (?<counted>\d+) tokens > (?<max>\d+) maximum")]
    private static partial Regex TooLong();

    [GeneratedRegex(@"The input \((?<counted>\d+) tokens\) plus the requested output \((?<output>\d+) tokens\) exceeds the model's context window of (?<max>\d+) tokens")]
    private static partial Regex InputAndOutput();
}