using System.Security.Cryptography;
using Tests.E2E.Fixtures;

namespace Tests.Integration.Fixtures;

// The speaker model the hub's image carries, taken out of the image's own build stage: what is published is a
// checkpoint, and only that stage makes of it what the hub runs. Kept in the machine's cache by what it was built from.
internal static class SpeakerModel
{
    private static readonly Lazy<Task<(string? Path, string? SkipReason)>> _model = new(FindAsync);

    public static Task<(string? Path, string? SkipReason)> GetAsync() => _model.Value;

    private static async Task<(string?, string?)> FindAsync()
    {
        var root = TestHelpers.FindSolutionRoot();
        var dockerfile = Path.Combine(root, "McpChannelVoice", "Dockerfile");
        var source = await Task.WhenAll(new[] { dockerfile, Path.Combine(root, "McpChannelVoice", "speaker-model", "export.py") }
            .Select(f => File.ReadAllBytesAsync(f)));
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "ziggurat-test-models",
            $"speaker-{Convert.ToHexStringLower(SHA256.HashData([.. source.SelectMany(b => b)]))[..16]}");
        var model = Path.Combine(directory, "speaker-embedding.onnx");
        if (File.Exists(model))
        {
            return (model, null);
        }

        try
        {
            // Beside where it goes and moved into place whole: two test processes may both be building it.
            var building = $"{directory}.{Guid.NewGuid():N}";
            var (exit, stdErr) = await DockerCli.RunAsync(
                TimeSpan.FromMinutes(15), "build", "--target", "speaker-model", "--output", building, "--file", dockerfile, root);
            if (exit != 0)
            {
                return (null, $"the speaker model could not be built: {DockerCli.Tail(stdErr)}");
            }

            Directory.CreateDirectory(directory);
            File.Move(Path.Combine(building, "speaker-embedding.onnx"), model, overwrite: true);
            Directory.Delete(building, recursive: true);
            return (model, null);
        }
        catch (Exception ex)
        {
            return (null, $"the speaker model could not be had: {ex.Message}");
        }
    }
}