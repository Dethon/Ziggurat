using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Infrastructure.Clients.Torrent;

namespace Tests.Integration.Fixtures;

// One Jackett for every fixture that asks for one, refcounted and taken down by the last to let go: each
// boot is seconds of a core, and nothing asked of it changes what it holds (searches alone), so the classes
// sharing it run beside each other as before.
public class JackettFixture : IAsyncLifetime
{
    private static readonly SemaphoreSlim _gate = new(1, 1);
    private static Jackett? _shared;
    private static int _refs;

    private Jackett? _held;

    public async Task InitializeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            _shared ??= await Jackett.StartAsync();
            _refs++;
            _held = _shared;
        }
        finally
        {
            _gate.Release();
        }
    }

    public JackettSearchClient CreateClient() =>
        (_held ?? throw new InvalidOperationException("Jackett not acquired. Call InitializeAsync first.")).CreateClient();

    public async Task DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_held is null || --_refs > 0)
            {
                return;
            }

            await _shared!.DisposeAsync();
            _shared = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed class Jackett(IContainer container, HostMountDirectory mount, string apiUrl) : IAsyncDisposable
    {
        private const int JackettPort = 9117;
        private const string ApiKey = "integrationtestapikey123";

        public static async Task<Jackett> StartAsync()
        {
            var mount = HostMountDirectory.Claim("jackett-test");
            var serverConfig = $$"""
                                 {
                                   "Port": {{JackettPort}},
                                   "AllowExternal": true,
                                   "APIKey": "{{ApiKey}}",
                                   "AdminPassword": null,
                                   "CacheEnabled": true,
                                   "CacheTtl": 2100,
                                   "CacheMaxResultsPerIndexer": 1000
                                 }
                                 """;
            await File.WriteAllTextAsync(Path.Combine(mount.Path, "ServerConfig.json"), serverConfig);

            var container = TestContainers.Container("lscr.io/linuxserver/jackett:0.24.306")
                .WithPortBinding(JackettPort, true)
                .WithEnvironment("PUID", "1000")
                .WithEnvironment("PGID", "1000")
                .WithEnvironment("TZ", "UTC")
                .WithBindMount(mount.Path, "/config/Jackett")
                .WithWaitStrategy(Wait.ForUnixContainer()
                    .UntilExternalTcpPortIsAvailable(JackettPort))
                .Build();

            await container.StartPatientlyAsync();

            var jackett = new Jackett(
                container, mount, $"http://{container.Hostname}:{container.GetMappedPublicPort(JackettPort)}/api/v2.0/");
            await jackett.WaitForApiReady();
            return jackett;
        }

        // Waits for the state, under a budget only a broken container exhausts: thirty tries of a second
        // each ran out while the suite was starting every other container at once beside a running stack,
        // for a Jackett that answers in four seconds on a quiet machine.
        private async Task WaitForApiReady()
        {
            using var httpClient = new HttpClient();
            httpClient.BaseAddress = new Uri(apiUrl);
            httpClient.Timeout = TimeSpan.FromSeconds(5);
            await Eventually.Until(async () =>
            {
                try
                {
                    return (await httpClient.GetAsync("server/config")).IsSuccessStatusCode;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    return false;
                }
            }, "Jackett's API to answer", ContainerReadiness.Budget, ContainerReadiness.Interval);
        }

        public JackettSearchClient CreateClient() => new(new HttpClient { BaseAddress = new Uri(apiUrl) }, ApiKey);

        public async ValueTask DisposeAsync()
        {
            await container.DisposeAsync();
            mount.Dispose();
        }
    }
}