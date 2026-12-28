using System.Text.RegularExpressions;
using Domain.Prompts;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.Unit.McpServers;

// The skill names modelkit's commands and options, and the kit is what takes them: a model follows the
// skill's word, so a command renamed in one and not in the other is a run that fails for everybody. What
// the commands do is held in the real image (SandboxModelkitE2ETests).
public partial class ModelkitTaughtTests
{
    private static readonly string _kit = File.ReadAllText(
        Path.Combine(TestHelpers.FindSolutionRoot(), "McpServerSandbox", "modelkit", "modelkit"));

    private static readonly IReadOnlySet<string> _commands =
        CommandOfTheKit().Matches(_kit).Select(m => m.Groups["name"].Value).ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void EveryCommandOfTheKit_IsTaughtByName()
    {
        _commands.Count.ShouldBeGreaterThan(3, "the kit's commands were not found; the scan itself is broken");

        _commands.Where(name => !BlenderModelingSkill.Body.Contains($"`modelkit {name}`", StringComparison.Ordinal))
            .ShouldBeEmpty();
    }

    [Fact]
    public void EveryCommandAndOptionTheSkillNames_IsOneTheKitTakes()
    {
        TaughtCommand().Matches(BlenderModelingSkill.Body).Select(m => m.Groups["name"].Value)
            .Where(name => !_commands.Contains(name))
            .ShouldBeEmpty();

        var options = TaughtOption().Matches(BlenderModelingSkill.Body).Select(m => m.Groups["name"].Value).ToList();
        options.ShouldNotBeEmpty();
        options.Where(option => option != "--help" && !_kit.Contains($"\"{option}\"", StringComparison.Ordinal))
            .ShouldBeEmpty();
    }

    [GeneratedRegex("""= command\("(?<name>[a-z]+)",""")]
    private static partial Regex CommandOfTheKit();

    [GeneratedRegex("`modelkit (?<name>[a-z]+)")]
    private static partial Regex TaughtCommand();

    [GeneratedRegex("`(?<name>--[a-z-]+)`")]
    private static partial Regex TaughtOption();
}