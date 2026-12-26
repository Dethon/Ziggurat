using System.Text.Json.Nodes;
using Domain.DTOs.Voice;
using Domain.Tools;
using Domain.Tools.Satellites;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Satellites;

// Whether a target a file announces to is reached, whatever keeps the file: one table of what the hub says against what
// it amounts to. The mounts' own tests keep what is theirs, the advice and what was left undone.
public class TargetCheckTests
{
    private const string Known = "Known satellites: kitchen-01 (room \"Kitchen\"), office-01 (room \"Fran's office\").";

    private static FakeSatellites Home() =>
        new(new SatelliteDescriptor("kitchen-01", "Kitchen"), new SatelliteDescriptor("office-01", "Fran's office"));

    private static Task<TargetCheck> CheckAsync(FakeSatellites hub, params string[] targets) =>
        TargetCheck.OfAsync(hub, [.. targets.Select(t => TargetCheck.Read(JsonNode.Parse(t)!.AsObject()))], CancellationToken.None);

    private static ToolErrorResult Refused(TargetCheck check) =>
        check.Refusal("target", "Nothing was kept.", reach => $"[{reach}]").ShouldNotBeNull();

    [Theory]
    [InlineData("""{"room": "Kitchen"}""")]
    [InlineData("""{"satelliteId": "office-01"}""")]
    [InlineData("""{"satelliteIds": ["kitchen-01", "office-01"]}""")]
    [InlineData("""{"all": true}""")]
    public async Task ATargetTheHubResolves_IsReached(string target)
    {
        var check = await CheckAsync(Home(), target);

        check.Reach.ShouldBe(TargetReach.Reached);
        check.Refusal("target", "Nothing was kept.", _ => "").ShouldBeNull();
    }

    [Theory]
    [InlineData("""{}""", TargetReach.NamesNothing, ToolError.Codes.InvalidArgument, "{satelliteId | satelliteIds | room | all}")]
    [InlineData("""{"all": false}""", TargetReach.NamesNothing, ToolError.Codes.InvalidArgument, "must name satellites")]
    [InlineData("""{"satelliteIds": []}""", TargetReach.NamesNothing, ToolError.Codes.InvalidArgument, "must name satellites")]
    // Not a target at all: the file is wrong, and says so, rather than the server failing on it.
    [InlineData("""{"room": 5}""", TargetReach.NamesNothing, ToolError.Codes.InvalidArgument, "must name satellites")]
    [InlineData("""{"satelliteId": "ghost-01"}""", TargetReach.UnknownSatellites, ToolError.Codes.NotFound, "ghost-01")]
    // One satellite of the two is there: ringing only that one would hide the typo.
    [InlineData("""{"satelliteIds": ["kitchen-01", "ghost-01"]}""", TargetReach.UnknownSatellites, ToolError.Codes.NotFound, "unknown satellite(s): ghost-01.")]
    [InlineData("""{"room": "Fran's attic"}""", TargetReach.ReachesNone, ToolError.Codes.NotFound, """{"room":"Fran's attic"} matches no satellite""")]
    public async Task ATargetThatReachesNothing_IsRefused_NamingTheSatellitesThereAre(
        string target, TargetReach reach, string code, string says)
    {
        var check = await CheckAsync(Home(), target);

        check.Reach.ShouldBe(reach);
        var refused = Refused(check);
        refused.ErrorCode.ShouldBe(code);
        refused.Message.ShouldStartWith("target");
        refused.Message.ShouldContain(says);
        // The household's rooms go in the hint: a message is kept with the metrics, which the operator reads.
        refused.Message.ShouldNotContain("office-01");
        refused.Hint.ShouldBe($"{Known} [{reach}]");
    }

    [Theory]
    [InlineData(null, TargetReach.HubAway, ToolError.Codes.TransientDependency, "not answering (connection refused)")]
    [InlineData(401, TargetReach.TokenRefused, ToolError.Codes.Authentication, "answered 401")]
    [InlineData(403, TargetReach.TokenRefused, ToolError.Codes.Authentication, "answered 403")]
    [InlineData(404, TargetReach.HubFailed, ToolError.Codes.TransientDependency, "answered 404")]
    [InlineData(500, TargetReach.HubFailed, ToolError.Codes.TransientDependency, "answered 500")]
    public async Task AHubThatCannotSay_IsWhatIsWrong_NeverTheTarget(int? status, TargetReach reach, string code, string says)
    {
        var hub = status is { } answered ? FakeSatellites.Answering(answered) : FakeSatellites.Away();

        var check = await CheckAsync(hub, """{"room": "Kitchen"}""");

        check.Reach.ShouldBe(reach);
        var refused = Refused(check);
        refused.ErrorCode.ShouldBe(code);
        refused.Message.ShouldContain(says);
        refused.Message.ShouldContain("target cannot be checked");
        refused.Message.ShouldEndWith("Nothing was kept.");
        refused.Hint.ShouldBe($"[{reach}]");
    }

    // A target naming nothing is wrong whatever the hub would say, so a retry when it is back is never invited.
    [Fact]
    public async Task ATargetNamingNothing_IsTheFilesFault_WhereTheHubIsAwayToo()
    {
        var check = await CheckAsync(FakeSatellites.Away(), """{"room": "Kitchen"}""", "{}");

        check.Reach.ShouldBe(TargetReach.NamesNothing);
        check.Index.ShouldBe(1);
        Refused(check).ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
    }

    [Fact]
    public async Task AHubWithNoSatellites_ReadsAsNone()
    {
        var refused = Refused(await CheckAsync(new FakeSatellites(), """{"all": true}"""));

        refused.Hint.ShouldNotBeNull().ShouldStartWith("Known satellites: none.");
    }

    // A file of several announcements asks who is there once, and the refusal is of the first that is wrong.
    [Fact]
    public async Task SeveralTargets_ReadTheRosterOnce_AndTheFirstUnreachedIsSaid()
    {
        var hub = Home();

        var check = await CheckAsync(hub, """{"room": "Kitchen"}""", """{"room": "attic"}""", """{"satelliteId": "ghost-01"}""");

        check.Reach.ShouldBe(TargetReach.ReachesNone);
        check.Index.ShouldBe(1);
        hub.RosterReads.ShouldBe(1);
    }
}