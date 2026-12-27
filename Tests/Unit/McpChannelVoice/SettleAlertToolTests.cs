using Domain.DTOs.Voice;
using McpChannelVoice.McpTools;
using McpChannelVoice.Services;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

// The agent's word that an alert ringing here ended on its person's channels.
public class SettleAlertToolTests
{
    // Rung out there, or shown to nobody, says nothing of whoever is in the room: it goes on here.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AnAlertThatEndedOnTheChannels_StopsHereOnlyWhenItWasDismissed(bool dismissed, bool stillRings)
    {
        var alerts = new ActiveAlertRegistry();
        using var cts = new CancellationTokenSource();
        alerts.Register(new AlertHandle(cts, ["kitchen-01"], "Glucose is low", AnnounceKind.Alarm, ["alert-1"]));
        var services = new ServiceCollection().AddSingleton(alerts).BuildServiceProvider();

        SettleAlertTool.McpRun("alert-1", services, dismissed);

        cts.IsCancellationRequested.ShouldBe(!stillRings);
        alerts.CountFor("kitchen-01").ShouldBe(stillRings ? 1 : 0);
    }

    [Fact]
    public void AnotherAlert_KeepsRinging()
    {
        var alerts = new ActiveAlertRegistry();
        using var cts = new CancellationTokenSource();
        alerts.Register(new AlertHandle(cts, ["kitchen-01"], "Glucose is low", AnnounceKind.Alarm, ["alert-1"]));
        var services = new ServiceCollection().AddSingleton(alerts).BuildServiceProvider();

        SettleAlertTool.McpRun("alert-2", services, dismissed: true);

        cts.IsCancellationRequested.ShouldBeFalse();
    }
}