namespace Domain.Prompts;

// What a model is asked for its conversation's summary, and how it reads that summary back
// (Sections/compaction.md). Why each says what it says is in the document, beside the words.
public static class CompactionPrompt
{
    public const string Name = "compaction";

    private static readonly PromptDocument _document = PromptDocuments.Section(Name);

    private static readonly PromptTemplate _summarised = _document.Part("summarised", "summary");

    private static readonly PromptTemplate _summarisedAfterWords = _document.Part("summarised-after-words", "summary");

    public static readonly string Ask = _document.Text;

    public static readonly string Cut = _document.Part("cut").Fill();

    public static string Summarised(string summary) => _summarised.Fill(("summary", summary));

    // Read right after the person's own latest messages (CompactedConversation.AsRead).
    public static string SummarisedAfterWords(string summary) => _summarisedAfterWords.Fill(("summary", summary));
}