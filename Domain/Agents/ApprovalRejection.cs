namespace Domain.Agents;

// What a call the person turned down leaves behind. The tool's result is what the model reads, and
// the turn ends on it; the line is what a transcript shows in its place, since the turn has no text of
// its own and a reload would otherwise show the question with nothing under it.
public static class ApprovalRejection
{
    private const string Prefix = "Tool execution was rejected by user: ";
    private const string Suffix = ". Waiting for new input.";
    private const string UnaskablePrefix = "Tool execution was refused: ";

    public static string ResultFor(string toolName) => $"{Prefix}{toolName}{Suffix}";

    // Nobody can be asked, so nobody turned the call down and no input is coming: the model is told so and to answer
    // without it, since somebody waits on its words. Not the person's prefix, so a transcript never shows it as turned
    // down.
    public static string UnaskableResultFor(string toolName, Unaskable why = Unaskable.AnAppAsks) =>
        $"{UnaskablePrefix}{toolName} " + why switch
        {
            Unaskable.AWorkerAsks =>
                "is a call its person is asked about each time, which a worker cannot ask them, so it was not run. "
                + "Leave what it is about ready, and say in your answer where it is and that the agent you work for can do it.",
            Unaskable.ItIsSpoken =>
                "is a call its person reads what it would do and answers each time, which cannot be done by ear, so it was not run. "
                + "Leave what it is about ready, and tell them it is, and that they can ask for it in the chat.",
            _ => "needs a person's approval, which an app's request cannot ask for, "
                 + "so it was not run. Carry on without it: answer with what you have, or say it could not be done."
        };

    public static string? ToolOf(string? result) =>
        result is not null && result.StartsWith(Prefix, StringComparison.Ordinal) && result.EndsWith(Suffix, StringComparison.Ordinal)
            ? result[Prefix.Length..^Suffix.Length]
            : null;

    // Whether a call's result says it never ran because nobody let it: turned down, or unaskable.
    public static bool Declined(string? result) =>
        ToolOf(result) is not null || result?.StartsWith(UnaskablePrefix, StringComparison.Ordinal) == true;

    // Whose call it is that nobody can be asked about.
    public enum Unaskable
    {
        AnAppAsks,
        AWorkerAsks,
        ItIsSpoken
    }

    public static string Line(string toolName) => $"{toolName.Split("__").Last()} was not run: it was turned down.";
}