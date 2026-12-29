using Domain.Tools.Web;

namespace Infrastructure.Clients.Browser;

// What a page shows, as its capture found it: a node for each thing listed, in the page's order, with the document
// of each frame under the frame that shows it. The page writes the names, the values and part of the states, so
// what is asked of a snapshot is read from its nodes, and never back out of its text.
public sealed record PageSnapshot(IReadOnlyList<SnapshotNode> Nodes)
{
    public static readonly PageSnapshot Empty = new([]);

    // As its reader is given it, a line a node.
    public string Text => string.Join('\n', Nodes.Select(node => node.Line));

    public int RefCount => Nodes.Count(node => node.Ref is not null);

    // Where the keyboard is, if on the page at all.
    public SnapshotNode? Focused => Nodes.FirstOrDefault(node => node.Focused);

    // Each document under the frame that shows it, by where that frame stands among the nodes.
    public PageSnapshot WithFrames(IReadOnlyDictionary<int, PageSnapshot> documents) => new(
    [
        .. Nodes.SelectMany((frame, at) => documents.TryGetValue(at, out var document)
            ? document.Nodes.Select(node => node with { Depth = frame.Depth + 1 + node.Depth }).Prepend(frame)
            : [frame])
    ]);

    // Cut down to what says this. The page's reader has no markup to write a selector from, only the names a
    // snapshot gave things.
    public PageSnapshot Saying(string sought) => Only(node => node.Says(sought));

    // Cut down to what is numbered from this one on: what a capture found that no listing had told.
    public PageSnapshot NumberedFrom(int first) => Only(node => node.Ref >= first);

    // What was asked for, what is above it to place it (the form or dialog it is in) and what is listed under it.
    private PageSnapshot Only(Func<SnapshotNode, bool> asked)
    {
        var keep = new bool[Nodes.Count];
        var above = new Stack<int>();
        int? under = null;

        foreach (var (at, node) in Nodes.Index())
        {
            while (above.TryPeek(out var last) && Nodes[last].Depth >= node.Depth)
            {
                above.Pop();
            }

            if (under is null || node.Depth <= under)
            {
                under = asked(node) ? node.Depth : null;
            }

            if (under is not null)
            {
                foreach (var kept in above.Append(at))
                {
                    keep[kept] = true;
                }
            }

            above.Push(at);
        }

        return new([.. Nodes.Where((_, at) => keep[at])]);
    }
}

// One thing a snapshot lists: `- role "name" [ref=e-N]: value [state]`, as deep as it is in what is around it.
public sealed record SnapshotNode(int Depth, string Role, string? Name = null)
{
    // The number of an element that has none yet, in a look that numbers nothing.
    public const int Unnumbered = 0;

    // The number its ref carries; null for what cannot be acted on.
    public int? Ref { get; init; }

    // Null for what holds none; blank for a field with only blanks in it.
    public string? Value { get; init; }

    public IReadOnlyList<string> State { get; init; } = [];

    // Whether it is a frame whose document gave no answer in time, so what is in it is not known rather than nothing.
    public bool Unread { get; init; }

    // Whether the keyboard is in it.
    public bool Focused { get; init; }

    private const string NoteRole = "note";

    // Our own word on what is listed around it, and nothing of the page's: no element is listed under this role.
    public static SnapshotNode Note(int depth, string words) => new(depth, NoteRole) { Value = words };

    public string Line => $"{new string(' ', Depth * 2)}- {Said}";

    private string Said => string.Concat(
    [
        Role,
        Name is null ? "" : $" \"{Name.Replace("\"", "\\\"")}\"",
        Ref is { } number ? $" [ref={ElementRef.For(number)}]" : "",
        Value is null ? "" : $": {Value}",
        .. State.Select(state => $" [{state}]"),
        Focused ? " [focused]" : ""
    ]);

    // By its name, its role, its value or a state, each also as a listing has it, and never by its ref's own digits.
    public bool Says(string sought) =>
        Role != NoteRole
        && new[] { (this with { Ref = null }).Said, Name }
            .Any(words => words?.Contains(sought, StringComparison.OrdinalIgnoreCase) is true);
}