using Domain.DTOs.Channel;

namespace Domain.Prompts;

// What the model is told ahead of a message sent in a side chat, and ahead of what went on in the main chat between two
// of them (Sections/side_chat.md). Why it says what it says is in the document, beside the words.
public static class SideChatPrompt
{
    public const string Name = "side_chat";

    private static readonly PromptDocument _document = PromptDocuments.Section(Name);

    private static readonly PromptTemplate _underWay = _document.Part("under-way", "said");

    public static string News { get; } = _document.Part("news").Fill();

    private static readonly string _rewritten = _document.Part("rewritten").Fill();

    private static readonly string _replying = _document.Part("replying").Fill();

    // A pure function of the note: it is rendered again on every request, for every message that carries one.
    public static string Note(SideChatNote note) => string.Join("\n\n", new[]
    {
        _document.Text,
        note.Rewritten ? _rewritten : null,
        note switch
        {
            { Replying: false } => null,
            { UnderWay: { } said } => _underWay.Fill(("said", said)),
            _ => _replying
        }
    }.OfType<string>());
}