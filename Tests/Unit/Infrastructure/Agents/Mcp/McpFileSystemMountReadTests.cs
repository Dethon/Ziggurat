using Domain.Contracts;
using Domain.DTOs;
using Infrastructure.Agents.Mcp;
using Infrastructure.Utils;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents.Mcp;

// What discovery makes of a filesystem resource body. Each claim a mount publishes arrives on the
// mount the registry holds, and a server that predates a claim publishes no field, which must read
// as the claim not made.
public class McpFileSystemMountReadTests
{
    private static readonly IReadOnlySet<string> _exec = new HashSet<string> { "fs_exec" };
    private static readonly IReadOnlySet<string> _none = new HashSet<string>();

    [Theory]
    [InlineData("host", ShellReach.Host)]
    public void APublishedShellReach_IsCarriedOnTheMount(string published, ShellReach expected)
    {
        var mount = McpFileSystemDiscovery.ReadMount(
            $$"""{"name":"box","mountPoint":"/box","description":"d","shellReach":"{{published}}"}""", _exec);

        mount.ShouldNotBeNull().Mount.ShellReach.ShouldBe(expected);
    }

    // A reach this agent does not know is not a reach it can reason about. Read as none rather than
    // refusing the mount: the mount still works, and the screen skips what it cannot place.
    [Fact]
    public void AnUnknownShellReach_ReadsAsNone()
    {
        McpFileSystemDiscovery.ReadMount(
                """{"name":"box","mountPoint":"/box","description":"d","shellReach":"orbit"}""", _none)
            .ShouldNotBeNull().Mount.ShellReach.ShouldBeNull();
    }

    [Fact]
    public void TheOtherClaims_AreCarriedBesideIt()
    {
        var mount = McpFileSystemDiscovery.ReadMount(
            """{"name":"box","mountPoint":"/box","description":"d","workspace":"home/u","landingTarget":true}""",
            _exec)?.Mount;

        mount.ShouldNotBeNull();
        mount.Workspace.ShouldBe("home/u");
        mount.IsLandingTarget.ShouldBeTrue();
        mount.Capabilities.ShouldBe(["exec"]);
    }

    // How a mount's edit matches arrives on the mount; a server from before the claim, or one naming a matching
    // this agent does not know, reads as the disk's — the stricter, so a judge of an edit never refuses less.
    [Theory]
    [InlineData("""{"name":"box","mountPoint":"/box","description":"d","editMatching":"first"}""", TextEditMatching.First)]
    [InlineData("""{"name":"box","mountPoint":"/box","description":"d","editMatching":"fuzzy"}""", TextEditMatching.Unique)]
    public void APublishedEditMatching_IsCarriedOnTheMount_AndNoneOrUnknownIsTheDisks(string json, TextEditMatching expected) =>
        McpFileSystemDiscovery.ReadMount(json, _none).ShouldNotBeNull().Mount.EditMatching.ShouldBe(expected);

    // Whether a streamed byte write reaches the mount (fs_blob_write, which no capability names) arrives on the
    // mount from the operations it is mounted with, so a judge of a transfer onto it refuses where its backend would.
    [Theory]
    [InlineData("""{"name":"box","mountPoint":"/box","description":"d","operations":["fs_read","fs_blob_write"]}""", true)]
    [InlineData("""{"name":"box","mountPoint":"/box","description":"d","operations":["fs_read"]}""", false)]
    public void WhetherTheMountTakesBytes_IsCarriedOnTheMount(string json, bool expected) =>
        McpFileSystemDiscovery.ReadMount(json, new HashSet<string> { "fs_read", "fs_blob_write" })
            .ShouldNotBeNull().Mount.TakesBytes.ShouldBe(expected);

    // A table to move by is the mount's only with the operation that moves by it: a server from before has neither.
    [Theory]
    [InlineData("""{"name":"box","mountPoint":"/box","description":"d","moveTable":"letters","operations":["fs_move_matching"]}""", "letters")]
    [InlineData("""{"name":"box","mountPoint":"/box","description":"d","moveTable":"letters","operations":["fs_read"]}""", null)]
    [InlineData("""{"name":"box","mountPoint":"/box","description":"d"}""", null)]
    public void TheTableAMovePicksFrom_IsCarriedOnTheMount(string json, string? expected) =>
        McpFileSystemDiscovery.ReadMount(json, new HashSet<string> { "fs_read", "fs_move_matching" })
            .ShouldNotBeNull().Mount.MoveTable.ShouldBe(expected);

    [Theory]
    [InlineData("""{"name":"box","mountPoint":"/box","description":"d","operations":["fs_read","fs_make_directory"]}""", true)]
    [InlineData("""{"name":"box","mountPoint":"/box","description":"d","operations":["fs_read"]}""", false)]
    public void WhetherTheMountMakesDirectories_IsCarriedOnTheMount(string json, bool expected) =>
        McpFileSystemDiscovery.ReadMount(json, new HashSet<string> { "fs_read", "fs_make_directory" })
            .ShouldNotBeNull().Mount.MakesDirectories.ShouldBe(expected);

    // An outpost from before the claim writes a file as it comes, which is what an agent then says of one cut short.
    [Theory]
    [InlineData("""{"name":"box","mountPoint":"/box","description":"d","arrivesWhole":true}""", true)]
    [InlineData("""{"name":"box","mountPoint":"/box","description":"d"}""", false)]
    public void WhetherAFileArrivesWhole_IsWhatTheMountSays(string json, bool expected) =>
        McpFileSystemDiscovery.ReadMount(json, _none).ShouldNotBeNull().ArrivesWhole.ShouldBe(expected);

    [Fact]
    public void ABodyWithNoName_IsNoMount()
    {
        McpFileSystemDiscovery.ReadMount("""{"mountPoint":"/box"}""", _none).ShouldBeNull();
    }

    // A server may serve several filesystems, so its tool list is the union of theirs; each
    // resource says which operations are its own, and the mount gets those alone.
    [Fact]
    public void PublishedOperations_AreTheMountsOwn()
    {
        var discovered = McpFileSystemDiscovery.ReadMount(
            """{"name":"box","mountPoint":"/box","description":"d","operations":["fs_read","fs_blob_read"]}""",
            new HashSet<string> { "fs_read", "fs_exec", "fs_blob_read" });

        discovered.ShouldNotBeNull().Mount.Capabilities.ShouldBe(["file_read"]);
        discovered.Operations.ShouldBe(["fs_read", "fs_blob_read"], ignoreOrder: true);
    }

    // A published operation the server has no tool for cannot be called, so it is not offered.
    [Fact]
    public void APublishedOperationTheServerDoesNotAdvertise_IsNotTheMounts()
    {
        McpFileSystemDiscovery.ReadMount(
                """{"name":"box","mountPoint":"/box","description":"d","operations":["fs_read","fs_exec"]}""",
                new HashSet<string> { "fs_read" })
            .ShouldNotBeNull().Operations.ShouldBe(["fs_read"]);
    }

    // An outpost or a kit server from before publishes no operations: its mount keeps the server's
    // whole tool list, as every mount did when a server served one filesystem.
    [Fact]
    public void NoPublishedOperations_FallBackToTheServers()
    {
        var discovered = McpFileSystemDiscovery.ReadMount(
            """{"name":"box","mountPoint":"/box","description":"d"}""",
            new HashSet<string> { "fs_read", "fs_exec" });

        discovered.ShouldNotBeNull().Mount.Capabilities.ShouldBe(["file_read", "exec"]);
        discovered.Operations.ShouldBe(["fs_read", "fs_exec"], ignoreOrder: true);
    }

    // Empty is a claim — this mount serves nothing — not the absence of one.
    [Fact]
    public void AnEmptyOperationsList_IsNoOperations()
    {
        McpFileSystemDiscovery.ReadMount(
                """{"name":"box","mountPoint":"/box","description":"d","operations":[]}""",
                new HashSet<string> { "fs_read" })
            .ShouldNotBeNull().Operations.ShouldBeEmpty();
    }

    // The union a backend declares goes out spelled as the other claims are (camelCase) and comes
    // back on the mount the registry holds.
    [Fact]
    public void ADeclaredUnion_IsPublishedAndCarriedOnTheMount()
    {
        var body = FileSystemServerResource.Describe(new SharingMount());

        body.ShouldContain("""
            "union":{"routeBy":"/triggers/*/trigger","claims":["glucose","sensor"],"fallback":false}
            """);
        var union = McpFileSystemDiscovery.ReadMount(body, _none).ShouldNotBeNull().Mount.Union.ShouldNotBeNull();
        union.RouteBy.ShouldBe("/triggers/*/trigger");
        union.Claims.ShouldBe(["glucose", "sensor"]);
        union.Fallback.ShouldBeFalse();
    }

    // What a mount asks its person about each time goes out beside its other claims; a server from before it, or one
    // naming half of it, asks about no more than it says.
    [Fact]
    public void WhatIsAskedAboutEachTime_IsPublishedAndCarriedOnTheMount()
    {
        var body = FileSystemServerResource.Describe(new AskingMount());

        body.ShouldContain("""
            "askedEachTime":{"writes":["rules/**"],"runs":["drafts/*/send"]}
            """);
        var asked = McpFileSystemDiscovery.ReadMount(body, _none).ShouldNotBeNull().Mount.AskedEachTime.ShouldNotBeNull();
        asked.Writes.ShouldBe(["rules/**"]);
        asked.Runs.ShouldBe(["drafts/*/send"]);
    }

    [Fact]
    public void AMountThatSaysNothingOfAskingEachTime_AsksAboutNoneSo()
    {
        McpFileSystemDiscovery.ReadMount("""{"name":"box","mountPoint":"/box","description":"d"}""", _none)
            .ShouldNotBeNull().Mount.AskedEachTime.ShouldBeNull();
        McpFileSystemDiscovery.ReadMount(FileSystemServerResource.Describe(new SharingMount()), _none)
            .ShouldNotBeNull().Mount.AskedEachTime.ShouldBeNull();
        var half = McpFileSystemDiscovery.ReadMount(
            """{"name":"box","mountPoint":"/box","description":"d","askedEachTime":{"runs":["send"]}}""", _none);
        half.ShouldNotBeNull().Mount.AskedEachTime.ShouldNotBeNull().Writes.ShouldBeEmpty();
    }

    // Unsaid, by a server from before the claim, it is not.
    [Fact]
    public void AMountThatIsItsPersonsAlone_IsReadAsSuch()
    {
        McpFileSystemDiscovery.ReadMount(FileSystemServerResource.Describe(new AskingMount()), _none)
            .ShouldNotBeNull().Mount.IsPersonal.ShouldBeTrue();
        McpFileSystemDiscovery.ReadMount(FileSystemServerResource.Describe(new SharingMount()), _none)
            .ShouldNotBeNull().Mount.IsPersonal.ShouldBeFalse();
        McpFileSystemDiscovery.ReadMount("""{"name":"box","mountPoint":"/box","description":"d"}""", _none)
            .ShouldNotBeNull().Mount.IsPersonal.ShouldBeFalse();
    }

    [Fact]
    public void AFallbackUnion_ReadsWithNoClaims()
    {
        McpFileSystemDiscovery.ReadMount(
                """{"name":"box","mountPoint":"/w","description":"d","union":{"routeBy":"/k","fallback":true}}""", _none)
            .ShouldNotBeNull().Mount.Union.ShouldBe(new FileSystemUnion("/k", [], true), new UnionComparer());
    }

    [Theory]
    [InlineData("""{"name":"box","mountPoint":"/w","description":"d","union":{"claims":["x"]}}""")]
    public void NoUnionOrOneRoutingByNothing_ReadsAsNone(string json)
    {
        McpFileSystemDiscovery.ReadMount(json, _none).ShouldNotBeNull().Mount.Union.ShouldBeNull();
    }

    private sealed class UnionComparer : IEqualityComparer<FileSystemUnion?>
    {
        public bool Equals(FileSystemUnion? x, FileSystemUnion? y) =>
            x is not null && y is not null && x.RouteBy == y.RouteBy && x.Fallback == y.Fallback && x.Claims.SequenceEqual(y.Claims);

        public int GetHashCode(FileSystemUnion? obj) => 0;
    }

    private sealed class AskingMount : FileSystemBackendBase
    {
        public override string FilesystemName => "mail";
        public override string DescribeMount => "Mail.";
        public override bool IsPersonal => true;
        public override AskedEachTimePaths AskedEachTime => new(["rules/**"], ["drafts/*/send"]);
    }

    private sealed class SharingMount : FileSystemBackendBase
    {
        public override string FilesystemName => "sugary-watches";
        public override string MountPoint => "/watchers";
        public override string DescribeMount => "Glucose watches.";
        public override FileSystemUnion Union => new("/triggers/*/trigger", ["glucose", "sensor"]);
    }
}