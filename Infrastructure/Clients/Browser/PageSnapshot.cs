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

    // Each document under the frame that shows it, by where that frame stands among the nodes.
    public PageSnapshot WithFrames(IReadOnlyDictionary<int, PageSnapshot> documents) => new(
    [
        .. Nodes.SelectMany((frame, at) => documents.TryGetValue(at, out var document)
            ? document.Nodes.Select(node => node with { Depth = frame.Depth + 1 + node.Depth }).Prepend(frame)
            : [frame])
    ]);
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

    // Whether the keyboard is in it.
    public bool Focused { get; init; }

    // Our own word on what is listed around it, and nothing of the page's: no element is listed as one.
    public static SnapshotNode Note(int depth, string words) => new(depth, "note") { Value = words };

    public string Line => string.Concat(
    [
        new string(' ', Depth * 2),
        "- ",
        Role,
        Name is null ? "" : $" \"{Name.Replace("\"", "\\\"")}\"",
        Ref is { } number ? $" [ref={ElementRef.For(number)}]" : "",
        Value is null ? "" : $": {Value}",
        .. State.Select(state => $" [{state}]"),
        Focused ? " [focused]" : ""
    ]);
}