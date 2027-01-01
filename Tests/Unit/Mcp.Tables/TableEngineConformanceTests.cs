using System.Text.RegularExpressions;
using System.Xml.Linq;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.Unit.Mcp.Tables;

// The engine a mount's tables are asked through carries a native library of tens of megabytes, so it is a
// project of its own that a server with tables takes, and no shared project hands it to the rest.
public class TableEngineConformanceTests
{
    private const string Engine = "Mcp.Tables";
    private const string Package = "DuckDB.NET.Data.Full";

    private static readonly string _root = TestHelpers.FindSolutionRoot();

    private static readonly IReadOnlyDictionary<string, XDocument> _projects = Directory.EnumerateDirectories(_root)
        .SelectMany(directory => Directory.EnumerateFiles(directory, "*.csproj"))
        .ToDictionary(file => Path.GetFileNameWithoutExtension(file), file => XDocument.Load(file));

    [Fact]
    public void TheNativeLibrary_IsTheEnginesAlone() =>
        _projects.Where(project => Included(project.Value, "PackageReference").Contains(Package))
            .Select(project => project.Key)
            .ShouldBe([Engine]);

    [Theory]
    [InlineData("Domain")]
    [InlineData("Infrastructure")]
    [InlineData("Mcp.Hosting")]
    public void NoProjectEveryServerTakes_HandsItTheEngine(string shared) =>
        Reaches(shared).ShouldBeFalse();

    // Published with BuildProjectReferences=false, or beside a server that is, an image holds the engine only
    // where its own Dockerfile brings the project in: base-sdk does not build it.
    [Fact]
    public void EveryImageOfAProjectThatTakesTheEngine_BringsItIn()
    {
        var takers = _projects.Keys.Where(name => name != "Tests" && Reaches(name)).ToList();

        takers.ShouldContain("McpServerSugary");
        takers.Where(name => !File.ReadAllText(Path.Combine(_root, name, "Dockerfile"))
                .Contains($"COPY [\"{Engine}/\", \"{Engine}/\"]", StringComparison.Ordinal))
            .ShouldBeEmpty();
    }

    // A statement means the same asked through a mount and run in the sandbox over the mount's files.
    [Fact]
    public void TheSandbox_RunsTheEnginesVersion()
    {
        var engine = _projects[Engine].Descendants("PackageReference")
            .Single(reference => (string?)reference.Attribute("Include") == Package)
            .Attribute("Version")!.Value;
        var sandbox = Regex.Match(
            File.ReadAllText(Path.Combine(_root, "McpServerSandbox", "Dockerfile")), @"ARG DUCKDB_VERSION=(\S+)");

        sandbox.Groups[1].Value.ShouldBe(engine);
    }

    private static bool Reaches(string project) =>
        References(project).Any(reference => reference == Engine || Reaches(reference));

    private static IReadOnlyList<string> References(string project) =>
        [.. Included(_projects[project], "ProjectReference")
            .Select(path => Path.GetFileNameWithoutExtension(path.Replace('\\', '/')))];

    private static IEnumerable<string> Included(XDocument project, string item) =>
        project.Descendants(item).Select(reference => (string?)reference.Attribute("Include") ?? "");
}