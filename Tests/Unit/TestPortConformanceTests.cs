using System.Text.RegularExpressions;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.Unit;

// An in-process server starts through TestPort.StartWebAsync or TestPort.StartAsync, which draw its ports
// inside the start and start it again on others when one was taken: the claim keeps test
// processes apart and nothing keeps out the rest of the machine, so under WSL's mirrored networking a port
// drawn and then bound by hand died on "address already in use" in a test about something else. A draw
// outside them binds nothing in this process, and says why here. A draw is never an address meant to be
// unreachable: released, it is free for any process to bind, and a second test run's server answered
// there; that is DeadEnd. A port meant to be held taken is bound at 0.
public partial class TestPortConformanceTests
{
    private static readonly Dictionary<string, (int Draws, string Why)> _drawsThatBindNothing = new()
    {
        [Path.Combine("Tests", "Integration", "Fixtures", "TestPort.cs")] =
            (5, "the allocator itself, the draw StartAsync starts with and a listener's"),
        [Path.Combine("Tests", "Unit", "TestPortTests.cs")] =
            (8, "the allocator's own tests, and the free ports offered after a taken one"),
        [Path.Combine("Tests", "Integration", "Clients", "MusicAssistantClientTests.cs")] =
            (1, "the free port offered after a taken one"),
        [Path.Combine("Tests", "Integration", "Accounts", "AccountsCommandTests.cs")] =
            (1, "a command run as the shipped binary, which must exit without ever binding it"),
        [Path.Combine("Tests", "E2E", "Fixtures", "WebChatStack.Containers.cs")] =
            (2, "published by Docker for the stack's Caddy, which can lose them the same way; Docker binds them, not this process, and the stack is not started again"),
        [Path.Combine("Tests", "E2E", "Fixtures", "DashboardAdminE2EFixture.cs")] =
            (1, "published by Docker for the stack's Caddy, which can lose it the same way; Docker binds it, not this process, and the stack is not started again")
    };

    [Fact]
    public void NoTest_DrawsAPortAndBindsItItself()
    {
        var root = TestHelpers.FindSolutionRoot();

        var offenders = TestFiles(root)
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

    // Listening on port 0 holds up every other listener of the machine under WSL (TestPort.Unprobed says how
    // long), so what does it is started once a run, or is in a test of what becomes of a port that is taken.
    private static readonly IReadOnlyList<string> _listeningOnPortZero =
    [
        Path.Combine("Tests", "TestJwks.cs"),
        Path.Combine("Tests", "E2E", "Fixtures", "DashboardAdminE2EFixture.cs"),
        Path.Combine("Tests", "E2E", "Fixtures", "DashboardE2EFixture.cs"),
        Path.Combine("Tests", "E2E", "Fixtures", "WebChatStack.Dictation.cs"),
        Path.Combine("Tests", "Integration", "Clients", "MusicAssistantClientTests.cs"),
        Path.Combine("Tests", "Integration", "McpServerTests", "CheckEgressTests.cs"),
        Path.Combine("Tests", "Integration", "Tunnels", "CuttableLinkTests.cs"),
        Path.Combine("Tests", "Unit", "ReaperStartTests.cs"),
        Path.Combine("Tests", "Unit", "TestPortTests.cs")
    ];

    [Fact]
    public void AListenerATestStartsForItself_AsksForItsPortByNumber()
    {
        var root = TestHelpers.FindSolutionRoot();

        TestFiles(root).Where(file => PortZero().IsMatch(File.ReadAllText(Path.Combine(root, file))))
            .Order(StringComparer.Ordinal)
            .ShouldBe(_listeningOnPortZero.Order(StringComparer.Ordinal), "TestPort.Listen starts a listener on a numbered port, and TestPort.StartWebAsync a server.");
    }

    private static IEnumerable<string> TestFiles(string root) =>
        Directory.EnumerateFiles(Path.Combine(root, "Tests"), "*.cs", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(root, file))
            .Where(file => !file.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Where(file => file != Path.Combine("Tests", "Unit", nameof(TestPortConformanceTests) + ".cs"));

    // TcpListener(address, 0) or `new(address, 0)`, Kestrel's Listen(address, 0) and ListenAnyIP(0).
    [GeneratedRegex(@"\b(TcpListener|Listen|new) ?\([\w.]*IPAddress\.\w+, 0\)|\bListen(AnyIP|Localhost)\(0\b")]
    private static partial Regex PortZero();

    // Either allocator called, or handed on as a draw.
    [GeneratedRegex(@"\b(GetAvailable|Unprobed)\b")]
    private static partial Regex Draw();
}