using System.Net;
using Agent.App;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Voice;
using Domain.Monitor;
using Infrastructure.Clients.Alerts;
using Infrastructure.Clients.Channels;
using Infrastructure.Clients.Topics;
using Infrastructure.Timers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Agents;

// Whoever may ask silences a person's glucose alarm by naming them, so the route answers the timers server's
// credential and no other: a caller refused stops nothing, and is told it could not ask rather than that all is quiet.
public sealed class AlertDismissalApiTests
{
    private const string Timers = "the-timers-credential";
    private static readonly Account _her = new("0a1b", "f1");

    [Theory]
    [InlineData(Timers, Timers, true)]
    [InlineData(Timers, "another-servers-credential", false)]
    // An agent that dials no timers server.
    [InlineData("", "", false)]
    public async Task OnlyTheTimersServer_StopsWhatRingsForAPerson(string held, string presented, bool stops)
    {
        var ringing = new RingingAlerts(TimeProvider.System);
        var stopped = ringing.Begin(new ChannelAlertNotification
        {
            AlertId = "a1",
            TenantId = _her.TenantId,
            People = [_her],
            Text = "Glucose is low",
            Kind = AnnounceKind.Alarm,
            EndsAt = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(30),
            ChannelsFrom = DateTimeOffset.UtcNow
        }).ShouldNotBeNull();
        var (port, agent) = await TestPort.StartWebAsync(on =>
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, on));
            builder.Services.AddSingleton(new AlertRelay(
                ConnectionSet.Of<IAlertChannel>([]), ringing, NullLogger<AlertRelay>.Instance, TimeProvider.System));
            var app = builder.Build();
            app.MapAlertDismissal(held);
            return app;
        });
        await using var _ = agent;
        await using var timers = new ServiceCollection()
            .AddLogging()
            .AddChannelAlertDismisser(new AgentClientConfig { BaseUrl = $"http://localhost:{port}" }, presented)
            .BuildServiceProvider();

        var answer = await timers.GetRequiredService<IChannelAlertDismisser>().DismissAsync(
            new AlertDismissal(_her.TenantId, _her), CancellationToken.None);

        answer.ShouldBe(stops ? [new DismissedAlert("Glucose is low", AnnounceKind.Alarm)] : null);
        stopped.IsCancellationRequested.ShouldBe(stops);
        TestPort.Release(port);
    }
}