namespace Tests.Integration.Fixtures;

// Owns the precondition both lemonade suites share: the lemonade:latest image exists. It reuses the
// compose-built image when present and otherwise builds it from DockerCompose/lemonade, so a machine
// that has never run the compose stack runs the tests instead of skipping them. The result is
// memoized process-wide because the two suites are separate fixtures xunit may initialize in
// parallel, and one build per test run is enough. Only an unusable docker or a failing build yields
// a SkipReason.
public class LemonadeImageFixture : IAsyncLifetime
{
    public const string Image = "lemonade:latest";

    private static readonly SemaphoreSlim _buildGate = new(1, 1);
    private static Task<string?>? _ensured;

    public string? SkipReason { get; private set; }

    public async Task InitializeAsync() => SkipReason = await EnsureAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    public static async Task<string?> EnsureAsync()
    {
        await _buildGate.WaitAsync();
        try
        {
            _ensured ??= BuildIfMissingAsync();
        }
        finally
        {
            _buildGate.Release();
        }
        return await _ensured;
    }

    private static async Task<string?> BuildIfMissingAsync()
    {
        try
        {
            if (await DockerCli.RunAsync(TimeSpan.FromSeconds(60), "image", "inspect", Image) is (0, _))
            {
                return null;
            }

            var dockerfileDir = Path.Combine(
                E2E.Fixtures.TestHelpers.FindSolutionRoot(), "DockerCompose", "lemonade");
            var (exit, stdErr) = await DockerCli.RunAsync(
                TimeSpan.FromMinutes(20), "build", "-t", Image, dockerfileDir);
            return exit == 0 ? null : $"docker image {Image} could not be built: {DockerCli.Tail(stdErr)}";
        }
        catch (Exception ex)
        {
            return $"docker image {Image} unavailable: {ex.Message}";
        }
    }
}