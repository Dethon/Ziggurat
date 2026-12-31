namespace Domain.Contracts;

// The text of a draft, Markdown to whoever writes it here and HTML in its person's mailbox, which is all that is kept of it:
// reading it back answers the Markdown it was written in, or some that is drawn the same.
public interface IDraftHtml
{
    // A draft's whole HTML with this as its own text, above what it quotes where it answers a message.
    string Begin(string markdown, string quoted);

    // The same draft with another text of its own, and the rest of it as it is.
    string Rewrite(string html, string markdown);

    DraftText Read(string html);
}

// Own: null where what was written here is not there any more, or holds what Markdown cannot say, so that writing it
// again would lose it. Rest: the letters of everything else, without the blanks a mail program lays as it likes.
public sealed record DraftText(string? Own, string Rest)
{
    public override string ToString() => nameof(DraftText);
}