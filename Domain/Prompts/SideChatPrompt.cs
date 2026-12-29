using Domain.DTOs.Channel;

namespace Domain.Prompts;

// What the model is told ahead of a message sent in a side chat (Sections/side_chat.md). Why it says what it says is in
// the document, beside the words.
public static class SideChatPrompt
{
    public const string Name = "side_chat";

    private static readonly PromptDocument _document = PromptDocuments.Section(Name);

    private static readonly PromptTemplate _news = _document.Part("news", "news");

    private static readonly PromptTemplate _newsSoFar = _document.Part("news-so-far", "news");

    // A pure function of the note: it is rendered again on every request, for every message that carries one.
    public static string Note(SideChatNote note) => note switch
    {
        { News: null } => _document.Text,
        { Replying: true } => $"{_document.Text}\n\n{_newsSoFar.Fill(("news", note.News))}",
        _ => $"{_document.Text}\n\n{_news.Fill(("news", note.News))}"
    };
}