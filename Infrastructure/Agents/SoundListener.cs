using System.Globalization;
using System.Text.RegularExpressions;
using Domain.Agents;
using Domain.Contracts;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Agents;

// A model that hears, asked about one recording in a request of its own: nothing of the conversation goes
// with it, so it costs what the sound does and leaves the conversation's cache where it is.
internal sealed partial class SoundListener(
    SoundListeningSettings settings, Func<IChatClient> client, ILogger<SoundListener>? logger = null) : ISoundListener
{
    // Compared 2026-12-23 over speech, beeps and near silence: with this Astra named all of it, to the
    // half second, and invented nothing.
    private const string Ask =
        "Write down what is heard in this recording, one line per event, each starting with its start time in seconds as "
        + "[12.5]. Speech word for word with who speaks (Speaker 1, Speaker 2), and every other sound (beeps, music, bangs, "
        + "noise) described in a few words. Note long silences. If there is nothing to hear, say only: nothing audible. "
        + "Never guess.";

    private const string CutShort = "(The account was cut short here: read a shorter stretch, from the last second above, for the rest.)";

    public async Task<string?> WriteDownAsync(byte[] mp3, double fromSeconds, CancellationToken ct)
    {
        using var asking = CancellationTokenSource.CreateLinkedTokenSource(ct);
        asking.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        try
        {
            using var asked = client();
            var answer = await asked.GetResponseAsync(
                [new ChatMessage(ChatRole.User, [new TextContent(Ask), ReadClips.Clip(mp3, "audio/mpeg", "to write down", 0)])],
                new ChatOptions
                {
                    MaxOutputTokens = settings.MaxOutputTokens,
                    Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low }
                },
                asking.Token);
            var heard = answer.Text.Trim();
            return (heard.Length, answer.FinishReason == ChatFinishReason.Length) switch
            {
                (0, _) => null,
                (_, true) => $"{InTheFile(heard, fromSeconds)}\n{CutShort}",
                _ => InTheFile(heard, fromSeconds)
            };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "{Model} did not write down a recording of {Bytes} bytes", settings.Model, mp3.Length);
            return null;
        }
    }

    // The model hears the stretch alone and counts from its start, so where that sits in the file is added here.
    private static string InTheFile(string heard, double fromSeconds) =>
        LineStart().Replace(heard, start => Time().Replace(start.Value, time =>
            (Seconds(time) + fromSeconds).ToString("0.#", CultureInfo.InvariantCulture)));

    private static double Seconds(Match time) =>
        double.Parse(time.Groups["seconds"].Value, CultureInfo.InvariantCulture)
        + (time.Groups["minutes"] is { Success: true } minutes ? 60 * double.Parse(minutes.Value, CultureInfo.InvariantCulture) : 0);

    [GeneratedRegex(@"^\s*\[[\d:.,\s\u2013-]+s?\]", RegexOptions.Multiline)]
    private static partial Regex LineStart();

    [GeneratedRegex(@"(?:(?<minutes>\d+):)?(?<seconds>\d+(?:\.\d+)?)")]
    private static partial Regex Time();
}