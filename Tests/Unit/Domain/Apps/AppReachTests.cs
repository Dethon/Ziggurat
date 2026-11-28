using Domain.Apps;
using Shouldly;

namespace Tests.Unit.Domain.Apps;

// What of the household an app reaches — its reads, the origins it talks to, the servers its asks may
// use and the paths it writes — and how an owner's approval narrows it: granted only what is in both, in
// the manifest's order, and what is left over waits on an owner.
public class AppReachTests
{
    private static readonly AppReach _asked = new()
    {
        Reads = ["/sugary", "/notes"],
        Connect = ["https://api.example.com"],
        Asks = ["vault", "sugary"]
    };

    [Fact]
    public void OfAManifest_IsWhatItReadsTalksToAndAsks() =>
        AppReach.Of(new AppManifest
        {
            Name = "Glucose", AccentColor = "#e9601f", Description = "Mine.",
            Reads = ["/sugary"], Connect = ["https://api.example.com"], Asks = ["vault"]
        }).ShouldBe(new AppReach { Reads = ["/sugary"], Connect = ["https://api.example.com"], Asks = ["vault"] });

    [Fact]
    public void WithinAnApproval_IsWhatBothName_InTheManifestsOrder() =>
        _asked.Within(new AppReach { Reads = ["/notes"], Asks = ["homeassistant", "sugary"] })
            .ShouldBe(new AppReach { Reads = ["/notes"], Asks = ["sugary"] });

    [Fact]
    public void BeyondAnApproval_IsWhatWaitsOnAnOwner() =>
        _asked.Beyond(new AppReach { Reads = ["/notes"], Asks = ["sugary"] })
            .ShouldBe(new AppReach { Reads = ["/sugary"], Connect = ["https://api.example.com"], Asks = ["vault"] });

    [Fact]
    public void NoApproval_GrantsNothing()
    {
        _asked.Within(null).IsEmpty.ShouldBeTrue();
        _asked.Beyond(null).ShouldBe(_asked);
    }

    [Fact]
    public void AReachAskingOnlyServers_IsNotEmpty()
    {
        new AppReach { Asks = ["vault"] }.IsEmpty.ShouldBeFalse();
        AppReach.None.IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public void TwoReaches_AreEqualOnlyWhenTheyAskTheSameServersToo()
    {
        var reads = new AppReach { Reads = ["/sugary"] };

        (reads with { Asks = ["vault"] }).ShouldNotBe(reads);
        (reads with { Asks = ["vault"] }).ShouldBe(new AppReach { Reads = ["/sugary"], Asks = ["vault"] });
        (reads with { Asks = ["vault"] }).GetHashCode().ShouldNotBe(reads.GetHashCode());
    }

    [Fact]
    public void AnApprovedServerOfNoServersShape_IsAProblem() =>
        new AppReach { Asks = ["vault", "mcp-vault.example.com", "Two words"] }.Problems("glucose")
            .ShouldBe([
                "space glucose's approved asks: 'mcp-vault.example.com' is no server's name",
                "space glucose's approved asks: 'Two words' is no server's name"
            ]);

    // A write pattern is covered only by the same pattern, as written: approving one light's action approves
    // neither every light's nor another spelling of the same one, and a broader approval covers no narrower ask.
    [Fact]
    public void AnApprovedWrite_CoversOnlyTheSamePattern_AsWritten()
    {
        var asked = new AppReach { Writes = ["/ha/light.kitchen/turn_on", "/ha/light.*/turn_off", "/notes/lists/**"] };
        var approved = new AppReach { Writes = ["/ha/light.kitchen/turn_on", "/ha/light.kitchen/turn_off", "/notes/**", "/notes/lists/**"] };

        asked.Within(approved).ShouldBe(new AppReach { Writes = ["/ha/light.kitchen/turn_on", "/notes/lists/**"] });
        asked.Beyond(approved).ShouldBe(new AppReach { Writes = ["/ha/light.*/turn_off"] });
        new AppReach { Writes = ["/ha/light.*/turn_on"] }.Within(new AppReach { Writes = ["/ha/light.kitchen/turn_on"] }).IsEmpty
            .ShouldBeTrue();
        new AppReach { Writes = ["/ha/Light.kitchen/turn_on"] }.Beyond(approved).Writes.ShouldBe(["/ha/Light.kitchen/turn_on"]);
    }

    // No approval, or one naming no writes (every space shared before approvals named them), grants none.
    [Fact]
    public void AnApprovalNamingNoWrites_GrantsNone()
    {
        var writing = new AppReach { Reads = ["/ha"], Writes = ["/ha/light.*/turn_*"] };

        writing.Within(null).Writes.ShouldBeEmpty();
        writing.Within(new AppReach { Reads = ["/ha"] }).ShouldBe(new AppReach { Reads = ["/ha"] });
        writing.Beyond(new AppReach { Reads = ["/ha"] }).ShouldBe(new AppReach { Writes = ["/ha/light.*/turn_*"] });
    }

    [Fact]
    public void OfAManifest_IsWhatItWritesToo() =>
        AppReach.Of(new AppManifest
        {
            Name = "Lights", AccentColor = "#e9601f", Description = "Mine.", Writes = ["/ha/light.*/turn_*"]
        }).ShouldBe(new AppReach { Writes = ["/ha/light.*/turn_*"] });

    [Fact]
    public void AReachAskingOnlyWrites_IsNotEmpty_AndUnequalToOneWritingNothing()
    {
        var writes = new AppReach { Writes = ["/timers"] };

        writes.IsEmpty.ShouldBeFalse();
        writes.ShouldNotBe(AppReach.None);
        writes.ShouldBe(new AppReach { Writes = ["/timers"] });
        writes.GetHashCode().ShouldNotBe(AppReach.None.GetHashCode());
    }

    // An approved pattern is judged by the manifest's own rule, so the section holds no pattern an app could
    // not have asked for: a wildcard mount point, a climb, or one under /apps.
    [Fact]
    public void AnApprovedWriteOfNoWritePatternsShape_IsAProblem() =>
        new AppReach { Writes = ["/timers", "/*/turn_on", "/notes/../vault", "/apps/glucose/app.json"] }.Problems("lights")
            .ShouldBe([
                $"space lights's approved writes: '/*/turn_on' is no write pattern: {AppManifest.WritePatternRule}",
                $"space lights's approved writes: '/notes/../vault' is no write pattern: {AppManifest.WritePatternRule}",
                $"space lights's approved writes: '/apps/glucose/app.json' is no write pattern: {AppManifest.WritePatternRule}"
            ]);
}