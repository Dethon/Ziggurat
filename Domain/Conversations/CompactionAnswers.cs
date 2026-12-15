using System.Globalization;

namespace Domain.Conversations;

// What the host answers a person who asked for their conversation's summary (/compact). The whole
// reply, kept in the conversation in the same words: the model is asked for the summary and never for
// an answer to the ask.
public static class CompactionAnswers
{
    public const string NothingYet = "Nothing to summarise: nothing has been said since the conversation began or was last summarised.";

    public const string TooShort = "This conversation is too short to need a summary.";

    // A worker's client and a harness's keep no summary; a turn in a conversation always has where.
    public const string NowhereToKeepIt = "This conversation cannot be summarised here.";

    // The Lemonade chat host's client neither reads a conversation through a summary nor keeps one.
    public const string NotOnThisModel = "A conversation cannot be summarised on this model. Pick another model and send /compact again.";

    public static string Summarised(int tokensBefore, int tokensAfter) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"Conversation summarised: about {tokensBefore:N0} tokens are now read as about {tokensAfter:N0}. Nothing was deleted, and the summary is read in place of what came before from here on.");

    public static string NotSummarised(string why) =>
        $"The conversation was not summarised: {why.TrimEnd('.')}. It is read whole, as before.";
}