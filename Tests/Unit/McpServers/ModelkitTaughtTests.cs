using System.Text.RegularExpressions;
using Domain.Prompts;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.Unit.Domain.Prompts;

namespace Tests.Unit.McpServers;

// The skills name modelkit's commands and options, and the kit is what takes them: a model follows a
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

    // The modelling skill is not for a model somebody already made, and whether that one is sound is what
    // the kit's check answers: the skill every command loads is where a request about it finds the kit.
    [Fact]
    public void TheSandboxSkill_NamesTheKit_ForAModelNobodyIsMaking() =>
        AgentPromptFixture.ServedSkills[SandboxSkill.Name].Body.ShouldContain("`modelkit check`");

    [Theory]
    [InlineData(BlenderModelingSkill.Name)]
    [InlineData(SandboxSkill.Name)]
    public void EveryCommandASkillNames_IsOneTheKitTakes(string skill)
    {
        var named = TaughtCommand().Matches(AgentPromptFixture.ServedSkills[skill].Body)
            .Select(m => m.Groups["name"].Value).ToList();

        named.ShouldNotBeEmpty();
        named.Where(name => !_commands.Contains(name)).ShouldBeEmpty();
    }

    [Fact]
    public void EveryOptionTheModellingSkillNames_IsOneTheKitTakes()
    {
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