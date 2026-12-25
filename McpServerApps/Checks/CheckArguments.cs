using McpServerApps.Vfs;

namespace McpServerApps.Checks;

// What a ./check asks for.
internal sealed record CheckArguments(
    IReadOnlyList<CheckViewport> Viewports, string Path, IReadOnlyList<string> Only, int? Parallel, bool Failed,
    IReadOnlyList<string> Refuse)
{
    // Viewports a check may ask for, and how large: a screenshot is one image the model is shown.
    public const int MaxViewports = 4;
    public const int MinViewportSide = 240;
    public const int MaxViewportSide = 3840;

    // `--viewport WxH` (repeatable), `--path /route`, `--only <file>` (repeatable: a file of checks/,
    // with or without the directory), `--failed` (alone of them a word with no value, and never beside
    // `--only`: each says which files), `--parallel N` and `--refuse <kind>` (repeatable, and never beside
    // `--failed`: what passes refused is no pass), or null for anything else.
    public static CheckArguments? Parse(IReadOnlyList<string> args, int maxParallel)
    {
        int? parallel = null;
        var viewports = new List<CheckViewport>();
        var only = new List<string>();
        var refuse = new List<string>();
        var route = "/";
        var failed = false;
        var i = 0;
        while (i < args.Count)
        {
            if (args[i] == "--failed")
            {
                failed = true;
                i++;
                continue;
            }

            if (i + 1 >= args.Count)
            {
                return null;
            }

            switch (args[i], args[i + 1])
            {
                case ("--viewport", var size) when size.Split('x') is [var w, var h]
                                                  && int.TryParse(w, out var width) && int.TryParse(h, out var height)
                                                  && width is >= MinViewportSide and <= MaxViewportSide
                                                  && height is >= MinViewportSide and <= MaxViewportSide:
                    viewports.Add(new CheckViewport(width, height));
                    break;
                case ("--path", var asked) when asked.StartsWith('/') && asked.Length <= 512 && !asked.Any(char.IsWhiteSpace):
                    route = asked;
                    break;
                case ("--only", var file) when AssertionName(file) is { } name:
                    only.Add(name);
                    break;
                case ("--parallel", var many) when int.TryParse(many, out var atOnce) && atOnce >= 1 && atOnce <= maxParallel:
                    parallel = atOnce;
                    break;
                case (CheckRefusals.Flag, var kind) when CheckRefusals.Kinds.Contains(kind, StringComparer.Ordinal):
                    refuse.Add(kind);
                    break;
                default:
                    return null;
            }

            i += 2;
        }

        return viewports.Count > MaxViewports || (failed && (only.Count > 0 || refuse.Count > 0))
            ? null
            : new CheckArguments(
                viewports.Count == 0 ? AppChecks.DefaultViewports : viewports.Distinct().ToList(), route, only.Distinct().ToList(), parallel, failed,
                refuse.Distinct().ToList());
    }

    // An assertion file's name in checks/, however the agent spelled it: `relato.js`, `checks/relato.js`,
    // `./checks/relato.js` or `relato`. Null for a path anywhere else.
    private static string? AssertionName(string file)
    {
        var name = file.StartsWith("./", StringComparison.Ordinal) ? file[2..] : file;
        name = name.StartsWith($"{AppActions.AssertionsDirectory}/", StringComparison.Ordinal) ? name[(AppActions.AssertionsDirectory.Length + 1)..] : name;
        name = name.EndsWith(".js", StringComparison.Ordinal) ? name : $"{name}.js";
        return name.Length > 3 && !name.Contains('/') && !name.Contains('\\') && name != ".js" ? name : null;
    }
}