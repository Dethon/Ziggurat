using System.Text.RegularExpressions;

namespace Domain.Tools.Mail.Reading;

// The earlier messages a reply carries under its own words, left out where they are to be read by themselves. Only what an
// earlier message of the conversation really says is left out: an answer written between its lines stays, with the line it
// answers, and so does all that is quoted of a message this mailbox never had.
public static partial class QuotedHistory
{
    // Words in a row that an earlier message has in the same order, however its lines were broken since. Fewer would take
    // a short answer for something somebody said before.
    private const int InARow = 3;

    // An attribution broken by its writer's program runs over this many lines at most, and so do the headers of a quote
    // before its subject.
    private const int MostAttribution = 4;
    private const int MostHeaders = 8;

    public static bool IsIn(string text) => StartOf(text.Split('\n')) >= 0;

    // `where`: what the reader is told holds the lines left out.
    public static string Fold(string text, IReadOnlyCollection<string> earlier, string where)
    {
        var lines = text.Split('\n');
        var start = earlier.Count == 0 ? -1 : StartOf(lines);
        if (start < 0)
        {
            return text;
        }

        var said = earlier.SelectMany(message => RunsOf([.. Edge, .. WordsOf(message), .. Edge])).ToHashSet(StringComparer.Ordinal);
        var quoted = lines[start..];
        var isHeader = HeadersIn(quoted);
        var told = IsSaid(quoted, isHeader, said);
        var runs = quoted.Index()
            .Aggregate(new List<List<int>>(), (runs, line) =>
            {
                if (line.Index == 0 || told[line.Index] != told[line.Index - 1])
                {
                    runs.Add([]);
                }

                runs[^1].Add(line.Index);
                return runs;
            });
        // Headers with nothing after them that was said before are somebody's own to show.
        return string.Join('\n', lines[..start].Concat(runs.SelectMany((run, at) =>
            run.Any(line => told[line] && !isHeader[line] && WordsOf(quoted[line]).Any())
                ? LeftOut([.. run.Select(line => quoted[line])], isAnswered: at < runs.Count - 1, where)
                : run.Select(line => quoted[line]))));
    }

    private static string[] Edge => [.. Enumerable.Repeat("", InARow - 1)];

    // The last line is what the words after it answer.
    private static IEnumerable<string> LeftOut(IReadOnlyList<string> lines, bool isAnswered, string where)
    {
        var said = lines.Where(line => WordsOf(line).Any()).ToList();
        var left = said.Count - (isAnswered ? 1 : 0);
        return left <= 0
            ? lines
            : new[] { "", $"[{left} {(left == 1 ? "line" : "lines")} quoted from earlier messages left out: {where}]", "" }
                .Concat(isAnswered ? [said[^1], ""] : []);
    }

    // Each line, whether an earlier message says it. A line without words goes with the one before it.
    private static bool[] IsSaid(string[] quoted, bool[] isHeader, HashSet<string> said)
    {
        var words = quoted
            .SelectMany((line, at) => isHeader[at] ? Edge.Select(edge => (Word: edge, At: -1)) : WordsOf(line).Select(word => (Word: word, At: at)))
            .Prepend((Word: "", At: -1)).Prepend((Word: "", At: -1))
            .Append((Word: "", At: -1)).Append((Word: "", At: -1))
            .ToList();
        var runs = RunsOf([.. words.Select(word => word.Word)]).Select(said.Contains).ToList();
        var unsaid = words.Index()
            .Where(word => word.Item.At >= 0
                           && !Enumerable.Range(word.Index - InARow + 1, InARow).Any(run => run >= 0 && run < runs.Count && runs[run]))
            .Select(word => word.Item.At)
            .ToHashSet();
        var told = new bool[quoted.Length];
        for (var at = 0; at < quoted.Length; at++)
        {
            told[at] = isHeader[at] || (WordsOf(quoted[at]).Any() ? !unsaid.Contains(at) : at == 0 || told[at - 1]);
        }

        return told;
    }

    private static IEnumerable<string> RunsOf(IReadOnlyList<string> words) =>
        Enumerable.Range(0, Math.Max(0, words.Count - InARow + 1)).Select(at => string.Join(' ', words.Skip(at).Take(InARow)));

    // Where the first quoted message begins, its attribution or headers and the rule drawn over them included; -1 where
    // nothing is quoted.
    private static int StartOf(string[] lines) =>
        Enumerable.Range(0, lines.Length).Cast<int?>().FirstOrDefault(at => HeadersAt(lines, at!.Value) > 0 || Quote().IsMatch(lines[at.Value])) is { } start
            ? start - lines.Take(start).Reverse().TakeWhile(IsBlank).Count()
            : -1;

    private static bool[] HeadersIn(string[] lines)
    {
        var isHeader = new bool[lines.Length];
        for (var at = 0; at < lines.Length; at++)
        {
            Array.Fill(isHeader, true, at, Math.Max(HeadersAt(lines, at), isHeader[at] ? 1 : 0));
        }

        return isHeader;
    }

    // How many lines from here on say whose words come next: none, where these do not.
    private static int HeadersAt(string[] lines, int at)
    {
        if (Divider().IsMatch(lines[at]))
        {
            return 1;
        }

        if (From().IsMatch(lines[at]))
        {
            var headers = lines.Skip(at).Take(MostHeaders).TakeWhile(line => !IsBlank(line)).ToList();
            var subject = headers.FindIndex(line => Subject().IsMatch(line));
            return subject > 0 && headers.Any(line => Sent().IsMatch(line)) ? subject + 1 : 0;
        }

        return AttributionBegins().IsMatch(lines[at])
            ? Enumerable.Range(1, Math.Min(MostAttribution, lines.Length - at))
                .FirstOrDefault(count => Attribution().IsMatch(string.Join(' ', lines.Skip(at).Take(count))))
            : 0;
    }

    private static bool IsBlank(string line) => !line.Any(c => char.IsLetterOrDigit(c));

    // Where a link leads is written over by more than one program on its way.
    private static IEnumerable<string> WordsOf(string text) =>
        Words().Matches(Address().Replace(text, " ")).Select(word => word.Value.ToLowerInvariant());

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Words();

    [GeneratedRegex(@"\]\([^()\s]+\)|https?://[^\s<>()\[\]""]+|\(link \d+[^)]*\)", RegexOptions.IgnoreCase)]
    private static partial Regex Address();

    [GeneratedRegex(@"^\s*>")]
    private static partial Regex Quote();

    [GeneratedRegex(
        @"^[>\s*]*-{2,}\s*(?:original message|forwarded message|mensaje original|mensaje reenviado)\s*-{2,}|^[>\s*]*(?:begin forwarded message|inicio del mensaje reenviado):",
        RegexOptions.IgnoreCase)]
    private static partial Regex Divider();

    [GeneratedRegex(@"^[>\s*]*(?:from|de)\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex From();

    [GeneratedRegex(@"^[>\s*]*(?:sent|date|enviado(?:\s+el)?|fecha)\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex Sent();

    [GeneratedRegex(@"^[>\s*]*(?:subject|asunto)\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex Subject();

    [GeneratedRegex(@"^[>\s*]*(?:on|el)\s", RegexOptions.IgnoreCase)]
    private static partial Regex AttributionBegins();

    [GeneratedRegex(@"^[>\s*]*(?:on|el)\s.{4,300}(?:wrote|escribi[óo])\s*:[\s*]*$", RegexOptions.IgnoreCase)]
    private static partial Regex Attribution();
}