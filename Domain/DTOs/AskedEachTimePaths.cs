using System.IO.Enumeration;

namespace Domain.DTOs;

// The calls on a mount its person is asked about every time, whatever they let through before: a change to a path
// Writes names, a run of an action file Runs does. Each is a path of the mount's own, `*` for any characters within a
// name and `**` for everything from there down.
public sealed record AskedEachTimePaths(IReadOnlyList<string> Writes, IReadOnlyList<string> Runs)
{
    // A directory is changed with all it holds, so one holding a covered path is asked about too.
    public bool OnChange(string path) => Writes.Any(covered => Covers(covered, path, orUnderIt: true));

    // An action file, by its own path.
    public bool OnRun(string path) => Runs.Any(covered => Covers(covered, path, orUnderIt: false));

    public bool HoldsRun(string directory) => Runs.Any(covered => Covers(covered, directory, orUnderIt: true));

    // Without regard to case, since a question too many costs a moment and one too few what it was there to stop.
    private static bool Covers(string covered, string path, bool orUnderIt)
    {
        var names = Names(path);
        var patterns = Names(covered);
        var everythingFrom = patterns.IndexOf("**");
        var depth = everythingFrom >= 0 ? everythingFrom : patterns.Count;
        return (names.Count == depth || (names.Count > depth ? everythingFrom >= 0 : orUnderIt))
               && names.Zip(patterns.Take(depth))
                   .All(pair => FileSystemName.MatchesSimpleExpression(pair.Second, pair.First, ignoreCase: true));
    }

    // Where the path ends once its `.` and `..` are followed, as the server that is handed it might.
    private static List<string> Names(string path) =>
        path.Split('/', StringSplitOptions.RemoveEmptyEntries).Aggregate(new List<string>(), (names, name) =>
        {
            switch (name)
            {
                case ".":
                    break;
                case "..":
                    names.RemoveRange(Math.Max(0, names.Count - 1), Math.Min(1, names.Count));
                    break;
                default:
                    names.Add(name);
                    break;
            }

            return names;
        });
}