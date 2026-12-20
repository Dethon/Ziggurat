using System.Text.RegularExpressions;
using Domain.Prompts;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.Unit.McpServerApps;

// The two sandbox commands the apps skill teaches, as a model would run them: what is taught is what the
// tests run in the real image (SandboxAppBuildE2ETests) and hold to the script it ships (AppsSkillTests).
public static partial class TaughtBuild
{
    // The script as the sandbox image ships it on a command's PATH, and the name its build goes by.
    public const string Run = "app-run";
    public const string Build = "app-build";

    public static string Script { get; } =
        File.ReadAllText(Path.Combine(TestHelpers.FindSolutionRoot(), "McpServerSandbox", Run));

    // The build of one app, as the skill spells it.
    public static string BuildOf(string slug) => Taught(BuildCommand()).Replace("<slug>", slug, StringComparison.Ordinal);

    // A command run in one app's copy, as the skill spells it.
    public static string RunIn(string slug, string command) =>
        Taught(RunCommand()).Replace("<slug>", slug, StringComparison.Ordinal).Replace("<command>", command, StringComparison.Ordinal);

    private static string Taught(Regex command)
    {
        var taught = command.Match(AppsSkill.Body);
        taught.Success.ShouldBeTrue($"the apps skill teaches {command}");
        return taught.Groups["command"].Value;
    }

    [GeneratedRegex("`(?<command>app-build <slug>)`")]
    private static partial Regex BuildCommand();

    [GeneratedRegex("`(?<command>app-run <slug> <command>)`")]
    private static partial Regex RunCommand();
}