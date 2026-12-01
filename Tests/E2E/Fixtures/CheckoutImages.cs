using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Docker.DotNet;
using Docker.DotNet.Models;

namespace Tests.E2E.Fixtures;

internal sealed record DockerBuildCommand(
    string FileName,
    string Arguments,
    IReadOnlyDictionary<string, string> Environment);

// The images the tests run, built from this checkout's code alone. One Docker serves every checkout and the
// stacks this machine runs, so a checkout's images are its own (ImageName): never compose's `<name>:latest`,
// which another checkout may have built last, and which a running container may need. This Docker drops an
// image once its tag moves on, even from under a container.
//
// An image is this code's when its label says so. The label is of what the source says, its base's with it,
// never of when it was touched: a branch switched to in place may differ by older files, or by one less.
internal static class CheckoutImages
{
    private const string SourceLabel = "ziggurat.tests.source";
    private const string CheckoutLabel = "ziggurat.tests.checkout";

    // target is cargo's: the sandbox image builds sandbox-runtime/ itself and never copies it.
    // node_modules is npm's: the Sugary image runs its own `npm ci`, and .dockerignore keeps the
    // host's out of the context, so an install on the host is not a source edit.
    private static readonly string[] _buildOutputDirs = ["bin", "obj", "target", "node_modules"];

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> _imageLocks = new();

    // The repository every image of this checkout's is in, and nothing else's is.
    internal static string RepositoryOf(string checkout) =>
        $"ziggurat-tests-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Root(checkout))))[..12]}/";

    // Whether it had to be built. Its base is seen to first, whoever else asks for it.
    internal static async Task<bool> EnsureAsync(string checkout, E2EImageSpec spec, CancellationToken ct)
    {
        if (spec.Base is not null)
        {
            await EnsureAsync(checkout, spec.Base, ct);
        }

        var imageName = spec.ImageNameIn(checkout);
        var gate = _imageLocks.GetOrAdd(imageName, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // The semaphore above only serialises threads within this process. Separate processes (E2E vs
            // benchmark as distinct `dotnet test` jobs) would otherwise duplicate the same build.
            await using var fileLock = await AcquireImageFileLockAsync(spec.Name, ct);

            // Read before the build, so a file edited while it runs still reads as another source.
            var source = SourceOf(checkout, spec);
            using var docker = new DockerClientBuilder().Build();
            if (await BuiltFromAsync(docker, imageName, ct) == source)
            {
                return false;
            }

            var elapsed = Stopwatch.StartNew();
            await RunDockerBuildAsync(checkout, CreateBuildCommand(checkout, spec, source), imageName, ct);
            Console.WriteLine($"[e2e] built {imageName} in {elapsed.Elapsed.TotalSeconds:0.0}s");
            await RemoveThoseOfCheckoutsGoneAsync(docker, ct);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    // Driving the docker CLI rather than Testcontainers' ImageFromDockerfileBuilder is
    // deliberate. The builder posts to the Engine /build endpoint, which serves the legacy
    // builder: its layer cache is disjoint from the one docker compose and buildx use, so
    // alternating between `docker compose up --build` and the tests meant a cold rebuild every
    // time, and the legacy builder ignores the --mount=type=cache NuGet mounts. Asking
    // Testcontainers for BuildKit (ImageBuildParameters.Version = "2") is not an option:
    // Docker.DotNet.Enhanced types JSONMessage.Aux as an object, BuildKit sends it as a base64
    // string, and the build throws while deserialising its own progress stream.
    //
    // BuildKit is also what lets a Dockerfile's `FROM base-sdk:latest` be this checkout's base.
    internal static DockerBuildCommand CreateBuildCommand(string checkout, E2EImageSpec spec, string source) =>
        new(
            "docker",
            $"build --file \"{Path.Combine(checkout, spec.Dockerfile)}\" --tag \"{spec.ImageNameIn(checkout)}\" "
            + (spec.Base is { } on ? $"--build-context \"{on.Name}:latest=docker-image://{on.ImageNameIn(checkout)}\" " : "")
            + $"--label \"{SourceLabel}={source}\" --label \"{CheckoutLabel}={Root(checkout)}\" "
            + $"--progress plain \"{Path.Combine(checkout, spec.Context)}\"",
            new Dictionary<string, string> { ["DOCKER_BUILDKIT"] = "1" });

    private static async Task RunDockerBuildAsync(
        string checkout, DockerBuildCommand command, string imageName, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(command.FileName, command.Arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = checkout
        };
        foreach (var (key, value) in command.Environment)
        {
            psi.Environment[key] = value;
        }

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start docker to build {imageName}.");

        // BuildKit writes its progress to stderr. Drain both pipes concurrently, or a build
        // chatty enough to fill one blocks forever while we wait on the other.
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            // Both reads have to be observed before the `using` disposes the process out from
            // under them, or the timeout path leaves two faulted tasks nobody ever looks at.
            await DrainAsync(stdout, stderr);
            throw;
        }

        var output = string.Join(Environment.NewLine, await stdout, await stderr);
        if (process.ExitCode == 0)
        {
            return;
        }

        var tail = string.Join(Environment.NewLine, output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .TakeLast(40)
            .Select(l => l.TrimEnd()));
        throw new InvalidOperationException(
            $"docker build failed for {imageName} (exit {process.ExitCode}):{Environment.NewLine}{tail}");
    }

    private static async Task DrainAsync(params Task<string>[] reads)
    {
        try
        {
            await Task.WhenAll(reads).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        }
        catch
        {
            // The build is already being torn down; whatever it managed to print no longer matters.
        }
    }

    // An OS file handle opened with FileShare.None is released automatically if the process
    // dies, so no stale-lock cleanup is needed. Bounded by the caller's CancellationToken
    // (the fixture timeout). One per image whichever checkout's it is, so a checkout leaves none behind.
    private static async Task<FileStream> AcquireImageFileLockAsync(string name, CancellationToken ct)
    {
        var lockPath = Path.Combine(Path.GetTempPath(), $"ziggurat-tests-image-{name}.lock");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
            }
        }
    }

    // Everything the image is built from, as it is now: the files it copies in, its Dockerfile, what keeps
    // files out of the context, and its base's.
    internal static string SourceOf(string checkout, E2EImageSpec spec)
    {
        using var source = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in FilesOf(checkout, spec))
        {
            // Each length says where what it measures ends, so no two sets of files read as the same bytes.
            var path = Encoding.UTF8.GetBytes(file);
            var content = File.ReadAllBytes(Path.Combine(checkout, file));
            source.AppendData(BitConverter.GetBytes(path.Length));
            source.AppendData(path);
            source.AppendData(BitConverter.GetBytes(content.LongLength));
            source.AppendData(content);
        }

        return Convert.ToHexStringLower(source.GetHashAndReset());
    }

    // A watched entry is usually a directory, but global.json is a single file the base-sdk image copies in.
    private static IEnumerable<string> FilesOf(string checkout, E2EImageSpec spec) =>
        spec.WatchedDirs
            .Select(watched => Path.Combine(checkout, watched))
            .SelectMany(watched => Directory.Exists(watched)
                ? Directory.EnumerateFiles(watched, "*", SearchOption.AllDirectories)
                : [watched])
            .Append(Path.Combine(checkout, spec.Dockerfile))
            .Append(Path.Combine(checkout, spec.Context, ".dockerignore"))
            .Where(File.Exists)
            .Select(file => Path.GetRelativePath(checkout, file).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(file => !file.Split('/').Intersect(_buildOutputDirs, StringComparer.OrdinalIgnoreCase).Any())
            .Concat(spec.Base is null ? [] : FilesOf(checkout, spec.Base))
            .Distinct()
            .Order(StringComparer.Ordinal);

    private static async Task<string?> BuiltFromAsync(IDockerClient docker, string imageName, CancellationToken ct)
    {
        try
        {
            var image = await docker.Images.InspectImageAsync(imageName, ct);
            return image.Config?.Labels?.TryGetValue(SourceLabel, out var source) == true ? source : null;
        }
        catch (DockerImageNotFoundException)
        {
            return null;
        }
    }

    // A checkout's images outlive it, gigabytes each, and only its own runs ever use them. One whose parent
    // is not here either may be another system's on the same Docker, and is left alone.
    private static async Task RemoveThoseOfCheckoutsGoneAsync(IDockerClient docker, CancellationToken ct)
    {
        var built = await docker.Images.ListImagesAsync(new ImagesListParameters
        {
            Filters = new Dictionary<string, IDictionary<string, bool>>
            {
                ["label"] = new Dictionary<string, bool> { [CheckoutLabel] = true }
            }
        }, ct);
        await Task.WhenAll(built
            .Where(image => image.Labels.TryGetValue(CheckoutLabel, out var checkout)
                            && !Directory.Exists(checkout)
                            && Directory.Exists(Path.GetDirectoryName(checkout)))
            .SelectMany(image => (image.RepoTags ?? [])
                .Where(tag => tag.StartsWith(RepositoryOf(image.Labels[CheckoutLabel]), StringComparison.Ordinal)))
            .Select(async name =>
            {
                try
                {
                    await docker.Images.DeleteImageAsync(name, new ImageDeleteParameters(), ct);
                }
                catch (DockerApiException)
                {
                    // Another build is removing it too, or a container still runs it: the next one sees to it.
                }
            }));
    }

    private static string Root(string checkout) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(checkout));
}