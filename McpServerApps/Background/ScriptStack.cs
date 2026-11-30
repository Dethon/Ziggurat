using System.Text.RegularExpressions;
using Domain.Apps;

namespace McpServerApps.Background;

// A background script's stack, put back in the lines of the file its author wrote. V8 counts from what it
// was given to evaluate (`<anonymous>:line:column`): its function's own first lines, then the library's
// one, then the script. The stack is the script's to write, so a place is one only where the served script
// has that line and column.
internal static partial class ScriptStack
{
    // How much of a stack is read, before anything is looked for in it: more than is kept, since putting it
    // in its file's lines shortens it. It may come with a megabyte made slow to search, and every run waits
    // on this one: unbounded, one took most of a minute.
    private const int MaxRead = AppErrorReport.MaxStack * 2;

    // The two lines V8 puts before a function's body, and the library's (ScriptLibrary.Text).
    private const int Before = 3;

    // Each place in the script, innermost first.
    public static IReadOnlyList<AppErrorPlace> Places(string? stack, string path, string script)
    {
        var lines = LineBreak().Split(script);
        return [.. Read(stack ?? "").Split('\n').Select(line => PlaceOn(line, path, lines)).OfType<AppErrorPlace>()];
    }

    // As its author reads it: each place in their script named by its file, and no line of what runs it.
    public static string? Readable(string? stack, string path, string script)
    {
        if (stack is null)
        {
            return null;
        }

        var lines = LineBreak().Split(script);
        return string.Join('\n', Read(stack).Split('\n')
            .Select(line => PlaceOn(line, path, lines) is { } place ? Location().Replace(line, $"{place}${{close}}")
                : Runner().IsMatch(line) ? null
                : line)
            .OfType<string>());
    }

    private static string Read(string stack) => stack.Length > MaxRead ? stack[..MaxRead] : stack;

    private static AppErrorPlace? PlaceOn(string stackLine, string path, IReadOnlyList<string> script)
    {
        var at = Location().Match(stackLine);
        if (!at.Success)
        {
            return null;
        }

        var (line, column) = (int.Parse(at.Groups["line"].Value) - Before, int.Parse(at.Groups["column"].Value));
        return line >= 1 && line <= script.Count && column >= 1 && column <= script[line - 1].Length + 1
            ? new AppErrorPlace(path, line, column)
            : null;
    }

    // Where a stack line says it is in what was evaluated, with the place that evaluated it before it.
    [GeneratedRegex(@"(?:eval at .*, )?<anonymous>:(?<line>\d{1,7}):(?<column>\d{1,7})(?<close>\)?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex Location();

    // A stack line of what runs a script: the file that evaluates it (bootstrap.mjs, which the library's lines
    // name too, as what evaluated them), or the evaluating itself.
    [GeneratedRegex(@"^\s+at (?:.*file:///runner/|new AsyncFunction \(<anonymous>\))", RegexOptions.CultureInvariant)]
    private static partial Regex Runner();

    // As JavaScript ends a line.
    [GeneratedRegex(@"\r\n|[\n\r\u2028\u2029]", RegexOptions.CultureInvariant)]
    private static partial Regex LineBreak();
}