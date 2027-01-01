using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.Metrics;
using Infrastructure.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.Integration.Metrics;

namespace Tests.Unit.Deployment;

// Every service is a health tile on the dashboard (user's decision, 2026-11-12): it beats its own heartbeat, the
// server beside it beats one for it (METRICS__HELPERS__<name>), or the dashboard probes it (HttpProbes). One that is
// none of these stops without anybody being told, so a service added to either compose file fails here until it is
// one, or is named below with why it cannot be.
public class HealthTileConformanceTests
{
    private const string Deployment = "deployment";
    private const string Kit = "kit";

    private const string RunsOnce = "it runs once and exits";
    private const string HelperPrefix = "METRICS__HELPERS__";

    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> _withoutOne =
        new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            [Deployment] = new Dictionary<string, string>
            {
                ["redis"] = "the tiles are kept in it, so without it there are none to turn red",
                ["observability"] = "it draws the tiles",
                ["caddy"] = "the dashboard is opened through it, so whoever sees a tile has just been answered by it",
                ["base-sdk"] = RunsOnce,
                ["agent-volume"] = RunsOnce,
                ["accounts-volume"] = RunsOnce,
                ["mcp-sugary-volume"] = RunsOnce,
                ["mcp-apps-volume"] = RunsOnce,
                ["mcp-mail-volume"] = RunsOnce,
                ["household-migration"] = RunsOnce
            },
            [Kit] = new Dictionary<string, string>
            {
                ["redis"] = "the library's own store, and without it the library's own tile turns red",
                ["plex"] = "the household's own, over its media: nothing of the assistant asks it anything",
                ["filebrowser"] = "the household's own, over its media: nothing of the assistant asks it anything",
                ["lemonade-forwarder"] = "a pipe to the household's Lemonade box, whose health its Keys page reads",
                ["base-sdk"] = RunsOnce,
                ["state-move"] = RunsOnce
            }
        };

    [Theory]
    [InlineData(Deployment)]
    [InlineData(Kit)]
    public async Task EveryService_IsAHealthTile_OrIsNamedWithWhyItIsNone(string file)
    {
        var services = Compose(file).Services.Keys;
        var tiles = await TilesAsync(file);

        services.Except(tiles).Except(_withoutOne[file].Keys).ShouldBeEmpty("services nobody is told have stopped");
        _withoutOne[file].Keys.Except(services).ShouldBeEmpty("named here and no longer a service");
        _withoutOne[file].Keys.Intersect(tiles).ShouldBeEmpty("named here as having no tile, and it has one");
    }

    // A probe of something that is not there, or that the dashboard cannot reach, is a tile red for ever.
    [Fact]
    public void EveryProbeOfTheDashboards_AsksTheServiceItIsTheTileOf()
    {
        var compose = Compose(Deployment);
        var dashboard = compose.Service("observability").Networks;

        foreach (var (service, url) in Probes())
        {
            new Uri(url).Host.ShouldBe(service);
            compose.Service(service).Networks.Intersect(dashboard).ShouldNotBeEmpty(service);
        }
    }

    private static ComposeFile Compose(string file) =>
        file == Deployment ? DeploymentFiles.Compose() : DeploymentFiles.KitCompose();

    private static async Task<IReadOnlyList<string>> TilesAsync(string file) =>
    [
        .. await Task.WhenAll(MetricsRegistrationContractTests.Hosts.Select(host => HeartbeatOfAsync((Action<IServiceCollection>)host[1]))),
        .. Compose(file).Services.Values
            .SelectMany(service => service.Environment.Keys)
            .Where(setting => setting.StartsWith(HelperPrefix, StringComparison.Ordinal))
            .Select(setting => setting[HelperPrefix.Length..]),
        .. file == Deployment ? Probes().Select(probe => probe.Service) : []
    ];

    private static IReadOnlyList<(string Service, string Url)> Probes() =>
    [
        .. JsonNode.Parse(File.ReadAllText(Path.Combine(TestHelpers.FindSolutionRoot(), "Observability", "appsettings.json")))!
            ["HttpProbes"]!.AsObject().Select(probe => (probe.Key, probe.Value!.GetValue<string>()))
    ];

    // The name a host beats under, from the host's own registration.
    private static async Task<string> HeartbeatOfAsync(Action<IServiceCollection> configure)
    {
        var beaten = new FirstHeartbeat();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Mock.Of<IHostApplicationLifetime>());
        configure(services);
        services.AddSingleton<IMetricsPublisher>(beaten);
        await using var provider = services.BuildServiceProvider();

        var heartbeat = provider.GetServices<IHostedService>().OfType<HeartbeatService>().Single();
        await heartbeat.StartAsync(CancellationToken.None);
        var service = await beaten.Service;
        await heartbeat.StopAsync(CancellationToken.None);
        return service;
    }

    private sealed class FirstHeartbeat : IMetricsPublisher
    {
        private readonly TaskCompletionSource<string> _service = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> Service => _service.Task;

        public void Publish(MetricEvent metricEvent)
        {
            if (metricEvent is HeartbeatEvent heartbeat)
            {
                _service.TrySetResult(heartbeat.Service);
            }
        }
    }
}