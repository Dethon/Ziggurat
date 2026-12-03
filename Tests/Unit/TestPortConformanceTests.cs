using System.Text.RegularExpressions;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.Unit;

// An in-process server starts through TestPort.StartWebAsync or TestPort.StartAsync, which draw its ports
// inside the start and start it again on others when one was taken between the probe and the bind: the
// claim and the probe keep test processes apart and nothing keeps out the rest of the machine, so under
// WSL's mirrored networking a port drawn and then bound by hand died on "address already in use" in a
// test about something else. A draw outside them binds nothing in this process, and says why here.
public partial class TestPortConformanceTests
{
    private static readonly Dictionary<string, (int Draws, string Why)> _drawsThatBindNothing = new()
    {
        [Path.Combine("Tests", "Integration", "Fixtures", "TestPort.cs")] =
            (2, "the allocator itself, and the draw StartAsync starts with"),
        [Path.Combine("Tests", "Unit", "TestPortTests.cs")] =
            (8, "the allocator's own tests, and the free ports offered after a taken one"),
        [Path.Combine("Tests", "Integration", "Clients", "MusicAssistantClientTests.cs")] =
            (2, "the free port offered after a taken one, and a server that is nowhere: nothing may listen there"),
        [Path.Combine("Tests", "Integration", "McpServerTests", "CheckEgressTests.cs")] =
            (1, "a port held taken on purpose, for the egress that cannot bind it"),
        [Path.Combine("Tests", "Integration", "Channels", "ChannelReceiveContractTests.cs")] =
            (1, "a channel server that is nowhere: nothing may listen there"),
        [Path.Combine("Tests", "Integration", "Clients", "LibreLinkUpClientTests.cs")] =
            (1, "a service that is nowhere: nothing may listen there"),
        [Path.Combine("Tests", "Integration", "Agents", "ThreadSessionDialPolicyTests.cs")] =
            (1, "an endpoint that is nowhere: nothing may listen there"),
        [Path.Combine("Tests", "Integration", "Accounts", "HouseholdServersAdminTests.cs")] =
            (1, "an agent that is nowhere: nothing may listen there"),
        [Path.Combine("Tests", "Integration", "Accounts", "HouseholdUsageAdminTests.cs")] =
            (1, "an observability host that is nowhere: nothing may listen there"),
        [Path.Combine("Tests", "Integration", "Accounts", "AccountsCommandTests.cs")] =
            (1, "a command run as the shipped binary, which must exit without ever binding it"),
        [Path.Combine("Tests", "E2E", "Fixtures", "WebChatStack.cs")] =
            (2, "published by Docker for the stack's Caddy, which can lose them the same way; Docker binds them, not this process, and the stack is not started again"),
        [Path.Combine("Tests", "E2E", "Fixtures", "DashboardAdminE2EFixture.cs")] =
            (1, "published by Docker for the stack's Caddy, which can lose it the same way; Docker binds it, not this process, and the stack is not started again")
    };

    [Fact]
    public void NoTest_DrawsAPortAndBindsItItself()
    {
        var root = TestHelpers.FindSolutionRoot();

        var offenders = Directory.EnumerateFiles(Path.Combine(root, "Tests"), "*.cs", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(root, file))
            .Where(file => !file.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Where(file => file != Path.Combine("Tests", "Unit", nameof(TestPortConformanceTests) + ".cs"))
            .Select(file => (File: file, Draws: Draw().Count(File.ReadAllText(Path.Combine(root, file)))))
            .Where(found => found.Draws != (_drawsThatBindNothing.TryGetValue(found.File, out var allowed) ? allowed.Draws : 0))
            .Select(found => $"{found.File}: {found.Draws} draws")
            .Order()
            .ToList();

        offenders.ShouldBeEmpty(
            "These draw ports a number of times the reasons above do not account for. A server starts on ports " +
            "drawn inside TestPort.StartWebAsync or TestPort.StartAsync; a draw that binds nothing is named above " +
            "with its reason, and one that no longer happens is taken off.");
    }

    // GetAvailable called, or handed on as a draw.
    [GeneratedRegex(@"\bGetAvailable\b")]
    private static partial Regex Draw();
}