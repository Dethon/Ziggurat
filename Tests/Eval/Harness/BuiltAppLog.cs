namespace Tests.Eval.Harness;

// What a turn built, and the whole run that led there: a directory per run, the app's files under the paths
// they have under /apps, beside the same file a failed run leaves.
public static class BuiltAppLog
{
    public static string Write(string directory, FailedRun run)
    {
        var folder = Path.Combine(directory, "apps", $"{FailureDump.Slug(run.Scenario.Name)}-{Guid.NewGuid():N}");
        FailureDump.Write(folder, run);
        foreach (var (path, content) in run.Recording.BuiltFiles)
        {
            var file = Path.Combine(folder, path.TrimStart('/'));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
        }

        return folder;
    }
}