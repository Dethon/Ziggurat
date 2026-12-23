using System.Text.RegularExpressions;

namespace Domain.Tools.Text;

// For an edit whose old text is not there: where the text most like it stands, and what it says exactly, so
// the next edit copies that instead of reading the file again. It is told in an error's hint and never its
// message: messages are kept with the metrics, and what a file holds is its household's alone.
public static partial class ClosestText
{
    // A longer text is placed and not repeated.
    private const int MostShown = 2_000;

    private sealed record Found(int FirstLine, int LastLine, string Text);

    // `afterOtherEdits` where the content already carries earlier edits of the same call: they are not
    // written when one fails, so the lines are not the file's.
    public static string? Hint(string content, string sought, bool afterOtherEdits = false)
    {
        var words = Words().Matches(sought).Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (words.Count == 0 || (InAnotherCase(content, sought) ?? MostAlike(content, sought, words)) is not { } found)
        {
            return null;
        }

        var closest = afterOtherEdits
            ? "Counting the edits before it, none of them written, the closest text is at "
            : "The closest text is at ";
        var lines = found.FirstLine == found.LastLine ? $"line {found.FirstLine}" : $"lines {found.FirstLine}-{found.LastLine}";
        return found.Text.Length > MostShown
            ? $"{closest}{lines}: read that part again and copy the text exactly."
            : $"{closest}{lines}:\n{found.Text}";
    }

    private static Found? InAnotherCase(string content, string sought)
    {
        var at = content.IndexOf(sought, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return null;
        }

        var firstLine = content.AsSpan(0, at).Count('\n') + 1;
        return new Found(firstLine, firstLine + sought.AsSpan().Count('\n'), content.Substring(at, sought.Length));
    }

    // The run of as many lines that holds the most of the sought words, where it holds more than half of
    // them. Of equals, one that starts with the sought text's own first line, then the earliest. One pass
    // that carries the counts from each run to the next: a file here may be 16 MB.
    private static Found? MostAlike(string content, string sought, IReadOnlyList<string> words)
    {
        var numbers = words.Index().ToDictionary(w => w.Item, w => w.Index, StringComparer.OrdinalIgnoreCase)
            .GetAlternateLookup<ReadOnlySpan<char>>();
        var lines = content.Split('\n');
        var asked = sought.Trim().Split('\n');
        var firstAsked = asked[0].Trim();
        var height = Math.Min(asked.Length, lines.Length);

        var run = new Queue<List<int>>(height + 1);
        var timesInRun = new int[words.Count];
        var held = 0;
        var best = (Held: 0, StartsAlike: false);
        var bestStart = 0;
        for (var last = 0; last < lines.Length; last++)
        {
            var entering = new List<int>();
            foreach (var word in Words().EnumerateMatches(lines[last]))
            {
                if (numbers.TryGetValue(lines[last].AsSpan(word.Index, word.Length), out var number))
                {
                    entering.Add(number);
                }
            }

            run.Enqueue(entering);
            held += entering.Count(number => timesInRun[number]++ == 0);
            if (run.Count > height)
            {
                held -= run.Dequeue().Count(number => --timesInRun[number] == 0);
            }

            var start = last - height + 1;
            if (start < 0)
            {
                continue;
            }

            var here = (held, lines[start].AsSpan().Trim().SequenceEqual(firstAsked));
            if (here.CompareTo(best) > 0)
            {
                best = here;
                bestStart = start;
            }
        }

        return best.Held * 2 > words.Count
            ? new Found(bestStart + 1, bestStart + height, string.Join('\n', lines, bestStart, height).TrimEnd('\r'))
            : null;
    }

    [GeneratedRegex(@"\w+")]
    private static partial Regex Words();
}