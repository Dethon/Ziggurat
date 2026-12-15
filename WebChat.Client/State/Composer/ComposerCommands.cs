using Domain.Monitor;

namespace WebChat.Client.State.Composer;

public sealed record ComposerCommand(string Word, string Description);

// The commands the composer offers by name while one is being typed.
public static class ComposerCommands
{
    private static readonly ComposerCommand _compact =
        new(ChatCommandWords.Compact, "Summarise this conversation and carry on from the summary");

    // The page's own, no command of the agent's: Continue, the cut-off reply's menu action, by name.
    // Its word is never sent (CarriesOn).
    private static readonly ComposerCommand _continue = new("/continue", "Carry on the reply that was cut off");

    // Not every command the agent takes: /cancel and /clear are Stop and a conversation's delete
    // here, and a word for each would be a second way to do what a control already does.
    // canContinue: the conversation ends on a turn that was cut off, which this person may carry on.
    public static IReadOnlyList<ComposerCommand> Offered(bool canContinue) => canContinue ? [_compact, _continue] : [_compact];

    // Only while the whole text is the start of a command's word: a slash further in, or anything
    // after the word, is a message.
    public static IReadOnlyList<ComposerCommand> Matching(string? text, bool canContinue = false) =>
        text is ['/', ..] && !text.Any(char.IsWhiteSpace)
            ? Offered(canContinue).Where(c => c.Word.StartsWith(text, StringComparison.OrdinalIgnoreCase)).ToList()
            : [];

    // Whether what is being sent is Continue's word while it is offered: the page carries the turn
    // on itself. With nothing to carry on, the word is a message like any other.
    public static bool CarriesOn(string? text, bool canContinue) =>
        canContinue && string.Equals(text?.Trim(), _continue.Word, StringComparison.OrdinalIgnoreCase);
}

// The commands offered for what is typed, and which of them the keyboard is on.
public sealed record CommandMenu(IReadOnlyList<ComposerCommand> Commands, int Highlighted = 0)
{
    public static readonly CommandMenu Closed = new([]);

    // The highlight is the composer's from one keystroke to the next, while the list under it shortens.
    public static CommandMenu For(string? text, int highlighted = 0, bool canContinue = false)
    {
        var commands = ComposerCommands.Matching(text, canContinue);
        return new CommandMenu(commands, Math.Clamp(highlighted, 0, Math.Max(0, commands.Count - 1)));
    }

    public bool IsOpen => Commands.Count > 0;

    // The word Enter or Tab writes into the box, or none once the text is that word: Enter then
    // sends it, where completing it again would never let it go.
    public string? Completion(string? text) =>
        IsOpen && !string.Equals(Commands[Highlighted].Word, text, StringComparison.OrdinalIgnoreCase)
            ? Commands[Highlighted].Word
            : null;

    // Where the highlight goes from here, round the list at either end.
    public int Moved(int by) => IsOpen ? ((Highlighted + by) % Commands.Count + Commands.Count) % Commands.Count : 0;
}