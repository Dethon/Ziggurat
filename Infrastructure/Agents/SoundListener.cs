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

    // Measured 2026-12-28 with this Astra, on two takes of a game's explosion of which the person had refused one.
    // Told to compare them, joined in one recording, it chose the other ten times of ten, in either order, and named
    // the fault (a soft onset, a low tone "almost electronic"), of which the account alone said nothing in eight.
    // Two pairs that differed less it could not rank: it leaned to whichever was played second. Told to mark one take
    // by itself it gave the refused one 8 of 10 too, so file_read says to ask how sounds differ. Asked after a whistle
    // and a woman's voice that were not there, it said so sixteen times of sixteen.
    private const string AskThen =
        "\n\nThen, after a blank line, answer this about the recording, from what is heard in it alone. It may take for "
        + "granted something that is not there: say so where it does, and where it cannot be told.\n";

    private const string CutShort = "(The account was cut short here: read a shorter stretch, from the last second above, for the rest.)";

    public async Task<string?> WriteDownAsync(byte[] mp3, double fromSeconds, string? question, CancellationToken ct)
    {
        using var asking = CancellationTokenSource.CreateLinkedTokenSource(ct);
        asking.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        try
        {
            using var asked = client();
            var ask = question is null ? Ask : Ask + AskThen + question;
            var answer = await asked.GetResponseAsync(
                [new ChatMessage(ChatRole.User, [new TextContent(ask), ReadClips.Clip(mp3, "audio/mpeg", "to write down", 0)])],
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
    // It strays from the form it was asked for now and then: a list, bold, a clock's time, a span.
    private static string InTheFile(string heard, double fromSeconds) =>
        TimesOfALine().Replace(heard, times => Time().Replace(times.Value, time =>
            (Seconds(time) + fromSeconds).ToString("0.#", CultureInfo.InvariantCulture)));

    private static double Seconds(Match time) =>
        time.Value.Split(':').Aggregate(0d, (sum, part) => 60 * sum + double.Parse(part, CultureInfo.InvariantCulture));

    [GeneratedRegex(@"(?<=^[\s>*_-]*(?:\d+[.)]\s+)?[*_]*)\[(?=[^\]]*\d)[\d:.,~s\s\u2013\u2014-]+\]", RegexOptions.Multiline)]
    private static partial Regex TimesOfALine();

    [GeneratedRegex(@"(?:\d+:){0,2}\d+(?:\.\d+)?")]
    private static partial Regex Time();
}