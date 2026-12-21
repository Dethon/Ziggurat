namespace Infrastructure.Clients.Browser;

// A snapshot cut down to what was asked for by its words: every line saying it, the lines above that place
// it (the form or dialog it is in) and what is listed under it. The page's reader has no markup to write a
// selector from, only the names a snapshot gave things.
public static class SnapshotFind
{
    private const string RefOpen = " [ref=";

    public static string Lines(string snapshot, string sought)
    {
        var lines = snapshot.Split('\n');
        var keep = new bool[lines.Length];
        var path = new Stack<int>();
        var underMatch = int.MaxValue;

        for (var i = 0; i < lines.Length; i++)
        {
            var indent = Indent(lines[i]);
            while (path.Count > 0 && Indent(lines[path.Peek()]) >= indent)
            {
                path.Pop();
            }

            if (indent <= underMatch)
            {
                underMatch = Says(lines[i], sought) ? indent : int.MaxValue;
            }

            if (underMatch != int.MaxValue)
            {
                keep[i] = true;
                foreach (var ancestor in path)
                {
                    keep[ancestor] = true;
                }
            }

            path.Push(i);
        }

        return string.Join('\n', lines.Where((_, i) => keep[i]));
    }

    public static int RefCount(string snapshot) => snapshot.Split(RefOpen).Length - 1;

    // By what the line says of its element, never by the ref's own digits.
    private static bool Says(string line, string sought)
    {
        var at = line.IndexOf(RefOpen, StringComparison.Ordinal);
        var close = at < 0 ? -1 : line.IndexOf(']', at);
        var said = close < 0 ? line : line[..at] + line[(close + 1)..];
        return said.Contains(sought, StringComparison.OrdinalIgnoreCase);
    }

    private static int Indent(string line) => line.Length - line.TrimStart(' ').Length;
}