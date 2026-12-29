using Domain.Tools.Web;

namespace Infrastructure.Clients.Browser;

// A page as it stands at one moment: its tree, and its readable text, a line a block.
public sealed record PageReading(PageSnapshot Tree, string Text)
{
    public IReadOnlyList<string> TextLines =>
        [.. Text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0)];
}

// What changed on a page between two readings of it, and how that is told.
public sealed class PageChanges
{
    private const int MaxRenumbered = 40;

    // Words a page writes into an element with no role are in no node of its tree, so they are told by themselves.
    private const int MaxTextLines = 15;
    private const int MaxTextLineLength = 300;

    private readonly PageSnapshot _before;
    private readonly PageSnapshot _after;
    private readonly IReadOnlyList<string> _removed;
    private readonly IReadOnlyList<SnapshotNode> _added;
    private readonly IReadOnlyList<SnapshotNode> _renumbered;
    private readonly IReadOnlyList<string> _appeared;

    public PageChanges(PageReading before, PageReading after)
    {
        (_before, _after) = (before.Tree, after.Tree);
        NotCompared = ReadInOne(_before, _after).Concat(ReadInOne(_after, _before)).ToHashSet();
        var (was, stands) = (Outside(_before, NotCompared), Outside(_after, NotCompared));
        var standing = stands.CountBy(Compared).ToDictionary();
        _removed =
        [
            .. was.Select(Compared).GroupBy(line => line)
                .SelectMany(alike => alike.Skip(standing.GetValueOrDefault(alike.Key)))
        ];
        _added = Past(was, stands, Compared);
        _renumbered = Renumbered(was, stands, _added);

        // What an added node is named by is told there, with its ref.
        var named = _added.Select(node => node.Name).ToHashSet();
        _appeared = [.. Past(before.TextLines, after.TextLines, line => line).Where(line => !named.Contains(line))];
    }

    // The frames, as they are listed, that one of the two readings has nothing of because they did not answer in time:
    // what is in them was not seen to come or to go.
    public IReadOnlySet<string> NotCompared { get; }

    // The keyboard moving is no change of the page's: every click moves it.
    public bool None => _removed.Count == 0 && _added.Count == 0 && _renumbered.Count == 0 && _appeared.Count == 0;

    // `acted` is the ref of what the gesture was done to; null for the page itself.
    public string Told(string gesture, string? acted) => string.Join('\n', Lines(gesture, acted)).TrimEnd();

    private IEnumerable<string> Lines(string gesture, string? acted)
    {
        yield return $"[{gesture}]";

        var actedOn = _after.Nodes.FirstOrDefault(node => node.Ref is { } number && ElementRef.For(number) == acted);
        if (actedOn is not null)
        {
            yield return $"[after: {(actedOn with { Depth = 0 }).Line}]";
        }

        // Where the next key goes, when it is not what was acted on: a Tab, or a page that moves it on its own.
        if (_after.Focused is { } focused && !ReferenceEquals(focused, actedOn) && focused.Ref != _before.Focused?.Ref)
        {
            yield return $"[focus on: {(focused with { Depth = 0, Focused = false }).Line}]";
        }

        foreach (var frame in NotCompared)
        {
            yield return $"[not compared: {frame.TrimStart()}, which did not answer in time]";
        }

        if (None)
        {
            yield return "[no visible changes]";
            yield break;
        }

        var told = _removed.Select(line => $"- {line}")
            .Prepend("")
            .Concat(_added.Select(node => $"+ {node.Line}"))
            .Concat(UpTo(MaxRenumbered, "new refs, in place of the ones these had:",
                [.. _renumbered.Select(node => $"* {node.Line}")],
                more => $"(and {more} more: web_snapshot lists them)"))
            .Concat(UpTo(MaxTextLines, "text appeared:",
                [.. _appeared.Select(line => $"> {(line.Length > MaxTextLineLength ? line[..MaxTextLineLength] + "..." : line)}")],
                more => $"(and {more} more lines: web_browse reads the page)"));
        foreach (var line in told)
        {
            yield return line;
        }
    }

    private static IEnumerable<string> UpTo(int most, string heading, IReadOnlyList<string> lines, Func<int, string> rest) =>
        lines.Count == 0 ? []
        : lines.Count <= most ? lines.Prepend(heading)
        : lines.Take(most).Prepend(heading).Append(rest(lines.Count - most));

    // A node as two readings are compared: without its ref, and without where the keyboard is.
    private static string Compared(SnapshotNode node) => (node with { Ref = null, Focused = false }).Line;

    private static IEnumerable<string> ReadInOne(PageSnapshot unread, PageSnapshot read)
    {
        var silent = unread.Nodes.Where(node => node.Unread).Select(Compared).ToHashSet();
        return read.Nodes.Zip(read.Nodes.Skip(1))
            .Where(pair => pair.Second.Depth > pair.First.Depth)
            .Select(pair => Compared(pair.First))
            .Where(silent.Contains);
    }

    // Without what is listed in the frames that read as these do.
    private static IReadOnlyList<SnapshotNode> Outside(PageSnapshot tree, IReadOnlySet<string> frames)
    {
        var kept = new List<SnapshotNode>();
        int? within = null;
        foreach (var node in tree.Nodes)
        {
            if (node.Depth > within)
            {
                continue;
            }

            within = frames.Contains(Compared(node)) ? node.Depth : null;
            kept.Add(node);
        }

        return kept;
    }

    // Those of `after` past as many as `before` had that read alike, in the order the page gives them.
    private static IReadOnlyList<T> Past<T>(IEnumerable<T> before, IEnumerable<T> after, Func<T, string> read)
    {
        var had = before.CountBy(read).ToDictionary();
        return
        [
            .. after.Index().GroupBy(item => read(item.Item))
                .SelectMany(alike => alike.Skip(had.GetValueOrDefault(alike.Key)))
                .OrderBy(item => item.Index)
                .Select(item => item.Item)
        ];
    }

    // Nodes that read as they did under another number: a control the page drew anew, or one that came to stand for
    // the next item of its list. The two readings cancel out, and nobody was told the number had gone.
    private static IReadOnlyList<SnapshotNode> Renumbered(
        IReadOnlyList<SnapshotNode> before, IReadOnlyList<SnapshotNode> after, IEnumerable<SnapshotNode> added)
    {
        var numbers = before.Where(node => node.Ref is not (null or SnapshotNode.Unnumbered))
            .ToLookup(Compared, node => node.Ref);
        var held = numbers.SelectMany(refs => refs).ToHashSet();
        var standing = after.Select(node => node.Ref).ToHashSet();
        return
        [
            .. after.Except(added).Where(node =>
                node.Ref is not null
                && !held.Contains(node.Ref)
                && numbers[Compared(node)].Any(old => !standing.Contains(old)))
        ];
    }
}