using Docker.DotNet;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;

namespace Tests.Integration.Fixtures;

// The real tse-extractor service (DockerCompose/tse-extractor) as a container of the test's own, its models baked into
// its image. Where Docker or the image cannot be had the fixture skips, by a SkipReason the tests gate on, as the
// Camoufox and Playwright containers' tests do.
public class TseExtractorFixture : IAsyncLifetime
{
    private const string Image = "tse-extractor:latest";
    private const int TsePort = 9098;

    // The enrolled voices, as piper said them, and a recording of each that is no enrolment.
    public static string Voices { get; } = Path.Combine(
        AppContext.BaseDirectory, "Integration", "McpChannelVoice", "Fixtures", "speaker-wavs");

    private IContainer? _container;
    private HostMountDirectory? _mount;

    public string? SkipReason { get; private set; }
    public string BaseUrl { get; private set; } = null!;

    // The enrolled takes and nothing else, as the container sees them.
    public string VoicesPath => _mount!.Path;

    public async Task InitializeAsync()
    {
        _mount = HostMountDirectory.Claim("tse-voices");
        foreach (var take in Directory.EnumerateFiles(Voices, "enroll-*.wav", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(_mount.Path, Path.GetRelativePath(Voices, take));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(take, copy);
        }

        // An image that cannot be had is the machine's lack (no Docker, nothing to build with), and the
        // tests skip on it; a container that has its image and does not start fails them.
        ContainerBuilder containerBuilder;
        try
        {
            containerBuilder = await ResolveImageAsync();
        }
        catch (Exception ex)
        {
            SkipReason = $"tse-extractor image could not be had: {ex.Message}";
            return;
        }

        _container = containerBuilder
            .WithPortBinding(TsePort, true)
            .WithBindMount(_mount.Path, "/voices", AccessMode.ReadOnly)
            // A thread per physical core is the sidecar's choice for a box of its own. Beside the full
            // suite those sixteen threads spun waiting on each other: one two-second extraction took ten
            // seconds and thirty-eight cores' worth, where alone it is a third of a second.
            .WithEnvironment("TSE_THREADS", "2")
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilHttpRequestIsSucceeded(r => r.ForPort(TsePort).ForPath("/health")))
            .Build();

        await _container.StartOrSayWhyAsync("tse-extractor", TimeSpan.FromMinutes(3));
        BaseUrl = $"http://{_container.Hostname}:{_container.GetMappedPublicPort(TsePort)}";
    }

    public HttpClient CreateHttpClient() => new() { BaseAddress = new Uri(BaseUrl) };

    // Reuse tse-extractor:latest when the compose stack has already built it; otherwise build it
    // from the Dockerfile so the fixture is self-provisioning. Rebuilding an existing image would
    // only re-stamp a fresh testcontainers session-id label and orphan the multi-GB layers.
    private static async Task<ContainerBuilder> ResolveImageAsync()
    {
        if (await ImageExistsAsync())
        {
            return TestContainers.Container(Image);
        }

        var dockerfileDir = Path.Combine(
            E2E.Fixtures.TestHelpers.FindSolutionRoot(), "DockerCompose", "tse-extractor");
        var image = new ImageFromDockerfileBuilder()
            .WithDockerfileDirectory(dockerfileDir)
            .WithDockerfile("Dockerfile")
            .WithName(Image)
            .WithDeleteIfExists(false)
            .WithCleanUp(false)
            .Build();

        // It downloads 400 MB of checkpoints and torch to export them with: minutes, not seconds.
        using var buildCts = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        await image.CreateAsync(buildCts.Token);
        return TestContainers.Container(image);
    }

    private static async Task<bool> ImageExistsAsync()
    {
        using var client = new DockerClientBuilder().Build();
        // An inspect, not a filtered listing: Docker Desktop reads every image for a listing, seconds of a core.
        try
        {
            await client.Images.InspectImageAsync(Image);
            return true;
        }
        catch (DockerImageNotFoundException)
        {
            return false;
        }
    }

    public async Task DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
        _mount?.Dispose();
    }
}