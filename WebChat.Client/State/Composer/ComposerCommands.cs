using System.Text.RegularExpressions;
using Domain.Monitor;

namespace WebChat.Client.State.Composer;

// Alias: another word for it, never written out. TakesWords: what it acts on follows on the same line.
public sealed record ComposerCommand(string Word, string Description, string? Alias = null, bool TakesWords = false)
{
    public bool StartsWith(string typed) =>
        Word.StartsWith(typed, StringComparison.OrdinalIgnoreCase)
        || Alias?.StartsWith(typed, StringComparison.OrdinalIgnoreCase) is true;

    public bool Is(string? typed) =>
        string.Equals(Word, typed, StringComparison.OrdinalIgnoreCase)
        || Alias is not null && string.Equals(Alias, typed, StringComparison.OrdinalIgnoreCase);
}

// Words asked beside the conversation rather than in it; none opens the side chat with nothing asked.
public sealed record AsideAsk(string? Words);

// The commands the composer offers by name while one is being typed.
public static partial class ComposerCommands
{
    private static readonly ComposerCommand _compact =
        new(ChatCommandWords.Compact, "Summarise this conversation and carry on from the summary");

    // The page's own, no command of the agent's: Continue, the cut-off reply's menu action, by name.
    // Its word is never sent (CarriesOn).
    private static readonly ComposerCommand _continue = new("/continue", "Carry on the reply that was cut off");

    // The page's own too: its words go to a side chat opened beside the conversation (AsksAside).
    private static readonly ComposerCommand _btw =
        new("/btw", "Ask something on the side, without interrupting this conversation", Alias: "/side", TakesWords: true);

    // Not every command the agent takes: /cancel and /clear are Stop and a conversation's delete
    // here, and a word for each would be a second way to do what a control already does.
    // canContinue: the conversation ends on a turn that was cut off, which this person may carry on.
    // canAskAside: there is a conversation for a side chat to be opened beside.
    public static IReadOnlyList<ComposerCommand> Offered(bool canContinue = false, bool canAskAside = false) =>
        [_compact, .. canAskAside ? [_btw] : Array.Empty<ComposerCommand>(), .. canContinue ? [_continue] : Array.Empty<ComposerCommand>()];

    // Only while the whole text is the start of a command's word: a slash further in, or anything
    // after the word, is a message.
    public static IReadOnlyList<ComposerCommand> Matching(string? text, bool canContinue = false, bool canAskAside = false) =>
        text is ['/', ..] && !text.Any(char.IsWhiteSpace)
            ? Offered(canContinue, canAskAside).Where(c => c.StartsWith(text)).ToList()
            : [];

    // Whether what is being sent is Continue's word while it is offered: the page carries the turn
    // on itself. With nothing to carry on, the word is a message like any other.
    public static bool CarriesOn(string? text, bool canContinue) =>
        canContinue && _continue.Is(text?.Trim());

    // What is asked on the side, or null for a message like any other. The word said twice is said once.
    public static AsideAsk? AsksAside(string? text) =>
        AsideRegex().Match(text ?? "") is { Success: true } asks
            ? new AsideAsk(asks.Groups["words"].Value.Trim() is { Length: > 0 } words ? words : null)
            : null;

    [GeneratedRegex(@"^\s*(/(btw|side)(?=\s|$)\s*)+(?<words>.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AsideRegex();
}

// The commands offered for what is typed, and which of them the keyboard is on.
public sealed record CommandMenu(IReadOnlyList<ComposerCommand> Commands, int Highlighted = 0)
{
    public static readonly CommandMenu Closed = new([]);

    // The highlight is the composer's from one keystroke to the next, while the list under it shortens.
    public static CommandMenu For(string? text, int highlighted = 0, bool canContinue = false, bool canAskAside = false)
    {
        var commands = ComposerCommands.Matching(text, canContinue, canAskAside);
        return new CommandMenu(commands, Math.Clamp(highlighted, 0, Math.Max(0, commands.Count - 1)));
    }

    public bool IsOpen => Commands.Count > 0;

    // The word Enter or Tab writes into the box, or none once the text is that word: Enter then
    // sends it, where completing it again would never let it go.
    public string? Completion(string? text) =>
        IsOpen && Commands[Highlighted] is var command && !command.Is(text) ? WrittenOut(command) : null;

    // With room for its words, where it takes any.
    public static string WrittenOut(ComposerCommand command) => command.TakesWords ? $"{command.Word} " : command.Word;

    // Where the highlight goes from here, round the list at either end.
    public int Moved(int by) => IsOpen ? ((Highlighted + by) % Commands.Count + Commands.Count) % Commands.Count : 0;
}