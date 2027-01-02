using Domain.Conversations;
using Domain.Tools.FileSystem;
using Domain.Tools.Todo;

namespace Domain.Prompts;

// What a model is asked for its conversation's summary, and how it reads that summary back
// (Sections/compaction.md). Why each says what it says is in the document, beside the words.
public static class CompactionPrompt
{
    public const string Name = "compaction";

    private static readonly PromptDocument _document = PromptDocuments.Section(Name);

    private static readonly PromptTemplate _summarised = _document.Part("summarised", "summary");

    private static readonly PromptTemplate _summarisedAfterWords = _document.Part("summarised-after-words", "summary");

    private static readonly PromptTemplate _skills = _document.Part("skills", "skills");

    private static readonly PromptTemplate _todos = _document.Part("todos", "todos");

    public static readonly string Ask = _document.Text;

    // Where the model finds what a summary left out, by the tools it calls.
    public static readonly string KeptInFull = _document.Part("kept-in-full", "root", "search", "read").Fill(
        ("root", ConversationFileSystem.Root),
        ("search", FileSystemToolFeature.Callable(VfsTextSearchTool.Name)),
        ("read", FileSystemToolFeature.Callable(VfsFileReadTool.Name)));

    public static readonly string Cut = _document.Part("cut").Fill();

    public static string Summarised(string summary) => _summarised.Fill(("summary", summary));

    // Read right after the summary of the part that wrote it, each item with how far it was.
    public static string TodosKept(TodoList todos) =>
        _todos.Fill(("todos", string.Join('\n', todos.Items.Select(i => $"{i.Number}. {TodoList.WordFor(i.Status)}: {i.Content}"))));

    // Read right after the person's own latest messages (CompactedConversation.AsRead).
    public static string SummarisedAfterWords(string summary) => _summarisedAfterWords.Fill(("summary", summary));

    // Read ahead of the summary of the part that loaded them: each skill's text as its load answered it.
    public static string SkillsKept(IEnumerable<string> loaded) => _skills.Fill(("skills", string.Join("\n\n", loaded)));
}