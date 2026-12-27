namespace Domain.Tools.FileSystem;

// One action file run by itself, `./name args`, read the way bash would read it — or not at all.
// Only a line whose words are proven to be bash's is one (ActionLine.AsBash): outside quotes, characters
// bash gives no meaning to; single quotes as bash keeps them; double quotes holding nothing bash would
// expand; a backslash escaping the next character. Anything else — a glob, a brace, a tilde, a comment, an
// operator, an open quote, a space bash would not split on — is null, which costs the caller only
// the sandbox it would have run in anyway. BareActionTests holds the parser to bash itself.
public sealed record BareAction(string Name, IReadOnlyList<string> Args)
{
    // The line an action file in the sandbox hands its mount (VfsCall.ActionAsync): the name, then
    // each word quoted so the mounts' reader (ActionLine) has it back as the one word it was.
    public string Command => Render(Name, Args);

    public static string Render(string name, IReadOnlyList<string> args) =>
        string.Join(' ', args.Select(Quote).Prepend($"./{name}"));

    // `quotedLineBreaks`: a line break inside single quotes is read as the character of its word it is to bash. Off
    // for the screen and the route, which also keep an action to one line; on for a judge that runs nothing and
    // asks only whether the line runs one action file (MockedBackend), so whatever Render writes reads back.
    public static BareAction? Parse(string command, bool quotedLineBreaks = false)
    {
        var line = ActionLine.Read(command);
        if (!line.AsBash || !(line.OneLine || quotedLineBreaks)
            || line.Words is not [var first, ..] || !first.StartsWith("./", StringComparison.Ordinal))
        {
            return null;
        }

        var name = first[2..];
        return IsName(name) && NamedPlainly(command, name)
            ? new BareAction(name, [.. line.Words.Skip(1)])
            : null;
    }

    // How an action file's catalog ends a run of an action it does not have: bash's own exit for a command not found.
    public const int NotFoundExit = 127;

    // What a catalog prints on stderr for an action it does not have, with the ones it does: one wording for the
    // catalogs that share it (timers, schedules, apps) and for a mocked run, which can know no catalog's own words.
    public static string NotFound(string name, IReadOnlyList<string> available) =>
        available.Count == 0
            ? $"command not found: {name}"
            : $"command not found: {name}\navailable: {string.Join(", ", available)}";

    // One word as the line spells it, quoted only where bash would read it as something else.
    public static string Quote(string word) =>
        word.Length > 0 && word.All(c => char.IsAsciiLetterOrDigit(c) || "-_./=:,@%+".Contains(c))
            ? word
            : $"'{word.Replace("'", "'\\''")}'";

    // An action's name as the line names it: nothing a tokenizer could read as more than one word.
    public static bool IsName(string name) =>
        name is not ("" or "." or "..")
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '+');

    // The name as typed, unquoted and unescaped: `./'x'` is the same program to bash, but a line
    // that spells it so is not the plain action line this route exists for.
    private static bool NamedPlainly(string command, string name)
    {
        var line = command.TrimStart(' ', '\t');
        var typed = $"./{name}";
        return line.StartsWith(typed, StringComparison.Ordinal)
               && (line.Length == typed.Length || line[typed.Length] is ' ' or '\t');
    }
}