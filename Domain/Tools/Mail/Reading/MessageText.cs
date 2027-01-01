using System.Text.RegularExpressions;
using Domain.Contracts;
using Domain.DTOs.Mail;

namespace Domain.Tools.Mail.Reading;

// What a message says, in the one form anything here gives it in: nothing in it that no reader would see, no code and no
// way in (MailSecrets), and its long links told by a number.
public sealed partial record MessageText(string Text, IReadOnlyList<string> Links)
{
    // Longer than anybody writes; what a machine wrote past it is said to be left out.
    private const int MostCharacters = 300_000;

    public static MessageText Of(MailBody body, string subject, IMailHtml html)
    {
        var said = Tidy(body.IsHtml ? html.AsMarkdown(body.Content) : body.Content);
        var (text, links) = MailLinks.Shorten(MailSecrets.Withhold(said[..Math.Min(said.Length, MostCharacters)], subject));
        return new MessageText(said.Length > MostCharacters ? $"{text}\n\n[the rest of it is too long to be read here]" : text, links);
    }

    // What is written of a message where there is a line for it: a subject, a preview, a name.
    public static string Line(string words, string about = "") => MailSecrets.Withhold(OneLine(words), about);

    public static string OneLine(string words) => Blanks().Replace(UnseenText.Without(words), " ").Trim();

    private static string Tidy(string text) =>
        EmptyLines().Replace(TrailingBlanks().Replace(UnseenText.Without(text.ReplaceLineEndings("\n")), ""), "\n\n").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Blanks();

    // Two at the end of a line break it, and mean nothing before an empty one.
    [GeneratedRegex(@"^[ \t]+$|(?<![ \t])[ \t]+(?=\n\s*\n|\z)", RegexOptions.Multiline)]
    private static partial Regex TrailingBlanks();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex EmptyLines();
}