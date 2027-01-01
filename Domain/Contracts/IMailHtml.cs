namespace Domain.Contracts;

// A message written in HTML, as text. What it hides is marked `[hidden: …]`, a link is `[name](its whole address)`, a
// picture is what it is said to show, and nothing it names is fetched.
public interface IMailHtml
{
    string AsMarkdown(string html);
}