using System.Globalization;

namespace Domain.Prompts;

// What a conversation worked persistently is told (Sections/persistent.md): the rules, the line that
// opens the note they travel in, the one that says the mode is over, the one ahead of a message that
// reached work in progress, and what a host that keeps the time itself says of the deadline and the
// hour. Why each says what it says is in the document, beside the words.
public static class PersistentPrompt
{
    public const string Name = "persistent";

    private static readonly PromptDocument _document = PromptDocuments.Section(Name);

    public static readonly string Instructions = _document.Text;

    public static readonly string Lead = _document.Part("lead").Fill();

    public static readonly string Ended = _document.Part("ended").Fill();

    public static readonly string MidWork = _document.Part("midwork").Fill();

    // Codex's spelling of both, which is the one the model has read on a plan.
    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss 'UTC'";

    private static readonly PromptTemplate _budget = _document.Part("budget", "deadline");

    private static readonly PromptTemplate _time = _document.Part("time", "now");

    public static string Budget(DateTimeOffset deadline) => _budget.Fill(("deadline", Spelled(deadline)));

    public static string Time(DateTimeOffset now) => _time.Fill(("now", Spelled(now)));

    private static string Spelled(DateTimeOffset moment) =>
        moment.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);
}