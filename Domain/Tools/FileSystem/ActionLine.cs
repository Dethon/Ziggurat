using System.Text;
using System.Text.RegularExpressions;

namespace Domain.Tools.FileSystem;

// A command line read for the action it runs, with bash's quoting and none of its expansion: single quotes keep
// everything literal; in double quotes a backslash escapes `"`, `\`, `$` and a backquote and stays before anything
// else; outside them it escapes the next character. Two readers ask it two things.
//   A mount's own catalog (/apps, /ha), which is no shell, takes the Words: whatever BareAction.Render wrote, and a
//   model's line even where bash would do more with it (`[255,0,0]` stays as typed), unless Problem says why not.
//   BareAction asks whether these are exactly the words bash would pass (AsBash), or leaves the line to the sandbox.
// OneLine: no word holds a line break, which bash keeps inside single quotes.
public sealed partial record ActionLine(IReadOnlyList<string> Words, string? Problem, bool AsBash, bool OneLine)
{
    // A message's key (MailNames.KeyOf), typed bare. bash keeps `~name` as it stands where nobody logs in by that name, and
    // no user of the sandbox has one a key could be.
    [GeneratedRegex(@"\G~k[0-9a-z]+(?!\S)", RegexOptions.CultureInvariant)]
    private static partial Regex MessageKey();

    public static ActionLine Read(string line)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        var inWord = false;
        var endsBare = false;
        string? problem = null;
        var asBash = true;
        var oneLine = true;

        void endWord()
        {
            if (inWord)
            {
                words.Add(word.ToString());
                problem ??= endsBare && words[^1].EndsWith(';') ? NoShell(";") : null;
            }

            word.Clear();
            inWord = false;
        }

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (char.IsWhiteSpace(c))
            {
                asBash &= c is ' ' or '\t';
                endWord();
                continue;
            }

            if (c == '\\' && IsAt(line, i + 1, '\n'))
            {
                asBash = false;
                i++;
                continue;
            }

            var starts = !inWord;
            inWord = true;
            endsBare = false;
            switch (c)
            {
                case '\'' or '"' when EndOfQuote(line, i) is var end:
                    if (end < 0)
                    {
                        return new ActionLine([], NeverClosed(c), AsBash: false, oneLine);
                    }

                    var quoted = line.AsSpan(i + 1, end - i - 1);
                    var breaks = quoted.ContainsAny('\n', '\r');
                    oneLine &= !breaks;
                    // What bash would expand inside double quotes is refused outright, escaped or not.
                    asBash &= c == '\'' || !(breaks || quoted.ContainsAny('$', '`'));
                    word.Append(c == '\'' ? quoted : Unescaped(quoted));
                    i = end;
                    break;

                case '\\' when i + 1 < line.Length:
                    asBash &= line[i + 1] != '\r';
                    word.Append(line[++i]);
                    break;

                default:
                    // A comment only where a word begins; inside one it is a character like any other.
                    asBash &= IsPlain(c) || (c == '#' && !starts) || (starts && MessageKey().IsMatch(line, i));
                    problem ??= BeginsShellSyntax(c, word) ? NoShell(ShellSyntax(line, i - word.Length)) : null;
                    word.Append(c);
                    endsBare = true;
                    break;
            }
        }

        endWord();
        return new ActionLine(words, problem, asBash && problem is null, oneLine);
    }

    private static bool IsAt(string line, int index, char c) => index < line.Length && line[index] == c;

    // The index of the quote that closes the one at `open`, or -1.
    private static int EndOfQuote(string line, int open)
    {
        var i = open + 1;
        while (i < line.Length && line[i] != line[open])
        {
            i += line[open] == '"' && line[i] == '\\' ? 2 : 1;
        }

        return i < line.Length ? i : -1;
    }

    private static string Unescaped(ReadOnlySpan<char> quoted)
    {
        var text = new StringBuilder();
        for (var i = 0; i < quoted.Length; i++)
        {
            var escapes = quoted[i] == '\\' && i + 1 < quoted.Length && quoted[i + 1] is '"' or '\\' or '$' or '`' or '\n';
            i += escapes ? 1 : 0;
            if (!escapes || quoted[i] != '\n')
            {
                text.Append(quoted[i]);
            }
        }

        return text.ToString();
    }

    // An operator or a redirection where one would stand by itself. Within a word (`?a=1&b=2`) it is taken for the
    // value it was meant as.
    private static bool BeginsShellSyntax(char c, StringBuilder before) =>
        c is ';' or '|' or '&' or '<' or '>' && before.Length == 0
        || c is '<' or '>' && before.Length == 1 && before[0] is '1' or '2';

    private static string ShellSyntax(string line, int start) =>
        new([.. line.Skip(start).TakeWhile(c => c is ';' or '|' or '&' or '<' or '>' || char.IsAsciiDigit(c))]);

    private static string NoShell(string found) =>
        $"'{found}' is not supported here: this is not a shell. Run one action per call — make this call again with the "
        + $"single action you want, then the next one separately. Quote it ('{found}') if it is part of a value.";

    private static string NeverClosed(char quote) =>
        $"A {(quote == '"' ? "double" : "single")} quote in the command is never closed, so nothing ran. "
        + "An apostrophe ends a single-quoted value: put such a value in double quotes (\"it's late\") or write the apostrophe as '\\''.";

    // Characters bash reads as themselves anywhere in an unquoted word. Letters beyond ASCII are plain: bash splits
    // on its IFS, space, tab and newline, alone.
    private static bool IsPlain(char c) =>
        char.IsAsciiLetterOrDigit(c)
        || c is '_' or '-' or '.' or '/' or ':' or '=' or ',' or '+' or '@' or '%'
        || (c > 127 && char.IsLetterOrDigit(c));
}