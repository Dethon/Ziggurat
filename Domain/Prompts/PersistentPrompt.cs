namespace Domain.Prompts;

// What a turn worked persistently is told (Sections/persistent.md): the rules, and the line that
// opens the note they travel in. Why each says what it says is in the document, beside the words.
public static class PersistentPrompt
{
    public const string Name = "persistent";

    private static readonly PromptDocument _document = PromptDocuments.Section(Name);

    public static readonly string Instructions = _document.Text;

    public static readonly string Lead = _document.Part("lead").Fill();
}