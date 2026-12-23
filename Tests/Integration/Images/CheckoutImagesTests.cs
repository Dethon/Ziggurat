using System.Formats.Tar;
using Docker.DotNet;
using Docker.DotNet.Models;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Images;

// Every checkout of the repository shares one Docker, so what a test starts must be its own checkout's, by
// what is in it: against real builds of a base and an image on it, in checkouts of two files each. A build
// and the look for what is left over after it are some six seconds of a core, so what makes code another
// source is Tests.Unit.E2E.CheckoutImagesTests', and here is what only Docker can say.
public sealed class CheckoutImagesTests : IAsyncLifetime
{
    // Named for this process. An image's locks are the machine's, one per name, and a second suite running beside
    // this one runs this test too: the two queued behind each other's builds, past a minute in a loaded run.
    private static readonly string _process = $"-{Environment.ProcessId}";
    private static readonly E2EImageSpec _base = new($"checkout-images-test-base{_process}", "Base.Dockerfile", ["lib"]);
    private static readonly E2EImageSpec _leaf = new($"checkout-images-test-leaf{_process}", "Leaf.Dockerfile", ["app"], _base);

    // A build under a loaded Docker is tens of seconds: the wait bounds a hang, and claims nothing of how long.
    private static readonly TimeSpan _buildsWithin = TimeSpan.FromMinutes(3);

    // A place other runs build from too: BuildKit keeps what it was sent by the path it came from, so a new
    // directory a run left six records in its cache for good each time.
    private readonly HostMountDirectory _place = HostMountDirectory.Claim("checkout-images");
    private readonly List<string> _checkouts = [];

    // The image another was put over: a build drops the one its tag moves off, tagging leaves it, nameless,
    // for every listing of images on this machine to read from then on.
    private string? _nameless;

    public Task InitializeAsync() => Task.CompletedTask;

    // One scenario, since every build is seconds of a core. Both checkouts start building with the leaf held, as
    // beside another checkout's build: what mine edits once its base is built is not in that base, and is in the
    // next, whoever has put another image under this checkout's name meanwhile, since what is there says what it
    // was built from. A checkout that is gone by then leaves no images once that build is done.
    [Fact]
    public async Task TwoCheckouts_EachRunTheirOwn_BuiltOnceFromWhatTheirSourceSays_EvenUnderTheOthersName_AndOneGoneLeavesNone()
    {
        var mine = Checkout("mine", lib: "my lib", app: "my app");
        var theirs = Checkout("theirs", lib: "their lib", app: "their app");
        Task first;
        // Waited for, as a build waits: another checkout's run may be building it.
        using var promptly = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await using (await CheckoutImages.AcquireImageFileLockAsync(_leaf.Name, promptly.Token))
        {
            first = Task.WhenAll(Ensure(mine), Ensure(theirs));
            await Eventually.Until(
                async () => await ExistsAsync(_base.ImageNameIn(mine)) && await ExistsAsync(_base.ImageNameIn(theirs)),
                "both bases to be built", _buildsWithin, TimeSpan.FromMilliseconds(250));
            Write(mine, "lib/code.txt", "my newer lib");
        }

        await first;
        (await HeldAsync(theirs)).ShouldBe("their lib, their app");
        (await HeldAsync(mine)).ShouldBe("my lib, my app");

        using var docker = new DockerClientBuilder().Build();
        var name = _leaf.ImageNameIn(mine).Split(':');
        _nameless = (await docker.Images.InspectImageAsync(_leaf.ImageNameIn(mine))).ID;
        await docker.Images.TagImageAsync(
            _leaf.ImageNameIn(theirs), new ImageTagParameters { RepositoryName = name[0], Tag = name[1] });
        (await HeldAsync(mine)).ShouldBe("their lib, their app");
        Directory.Delete(theirs, recursive: true);

        (await Ensure(mine)).ShouldBeTrue("an edit to the base is built next time");
        (await HeldAsync(mine)).ShouldBe("my newer lib, my app");
        (await Ensure(mine)).ShouldBeFalse("the same code is not built again");
        // Another test's build may be the one removing them.
        await Eventually.Until(
            async () => !await ExistsAsync(_leaf.ImageNameIn(theirs)) && !await ExistsAsync(_base.ImageNameIn(theirs)),
            "the gone checkout's images to be removed", _buildsWithin, TimeSpan.FromMilliseconds(250));
        (await ExistsAsync(_base.ImageNameIn(mine))).ShouldBeTrue();
    }

    public async Task DisposeAsync()
    {
        using var docker = new DockerClientBuilder().Build();
        foreach (var name in _checkouts.SelectMany(c => new[] { _leaf.ImageNameIn(c), _base.ImageNameIn(c) }).Append(_nameless).OfType<string>())
        {
            if (await ExistsAsync(name))
            {
                await docker.Images.DeleteImageAsync(name, new ImageDeleteParameters { Force = true });
            }
        }

        _checkouts.Where(Directory.Exists).ToList().ForEach(c => Directory.Delete(c, recursive: true));
        _place.Dispose();
        new[] { _base.Name, _leaf.Name }.Select(CheckoutImages.LockPath).Where(File.Exists).ToList().ForEach(File.Delete);
    }

    private static Task<bool> Ensure(string checkout) =>
        CheckoutImages.EnsureAsync(checkout, _leaf, CancellationToken.None);

    // The base by the name its Dockerfile gives it, as every Dockerfile here names base-sdk. Both are FROM
    // scratch, since a build asks the registry what any other image's tag is now.
    private string Checkout(string name, string lib, string app)
    {
        var checkout = Directory.CreateDirectory(Path.Combine(_place.Path, name)).FullName;
        _checkouts.Add(checkout);
        File.WriteAllText(Path.Combine(checkout, "Base.Dockerfile"), "FROM scratch\nCOPY [\"lib/\", \"/held/lib/\"]\n");
        File.WriteAllText(Path.Combine(checkout, "Leaf.Dockerfile"),
            $"FROM {_base.Name}:latest AS built\nFROM scratch\n"
            + "COPY --from=built /held/lib /held/lib\nCOPY [\"app/\", \"/held/app/\"]\n");
        Write(checkout, "lib/code.txt", lib);
        Write(checkout, "app/code.txt", app);
        return checkout;
    }

    // Older than any build, as a file another checkout had for long.
    private static void Write(string checkout, string path, string content)
    {
        var file = Path.Combine(checkout, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1));
    }

    private static async Task<string> HeldAsync(string checkout)
    {
        var held = await FilesAsync(checkout);
        return $"{held["held/lib/code.txt"]}, {held["held/app/code.txt"]}";
    }

    // What the image a fixture would start by name holds, off a container of it that is never started: it
    // has nothing to run.
    private static async Task<IReadOnlyDictionary<string, string>> FilesAsync(string checkout)
    {
        using var docker = new DockerClientBuilder().Build();
        var container = await docker.Containers.CreateContainerAsync(
            new CreateContainerParameters { Image = _leaf.ImageNameIn(checkout), Cmd = ["nothing"] });
        try
        {
            var archive = await docker.Containers.GetArchiveFromContainerAsync(
                container.ID, new ContainerPathStatParameters { Path = "/held" }, false);
            await using var entries = new TarReader(archive.Stream.ShouldNotBeNull());
            var files = new Dictionary<string, string>();
            while (await entries.GetNextEntryAsync(copyData: true) is { } entry)
            {
                if (entry.DataStream is { } data)
                {
                    files[entry.Name] = await new StreamReader(data).ReadToEndAsync();
                }
            }

            return files;
        }
        finally
        {
            await docker.Containers.RemoveContainerAsync(container.ID, new ContainerRemoveParameters { Force = true });
        }
    }

    private static async Task<bool> ExistsAsync(string name)
    {
        using var docker = new DockerClientBuilder().Build();
        try
        {
            await docker.Images.InspectImageAsync(name);
            return true;
        }
        catch (DockerImageNotFoundException)
        {
            return false;
        }
    }
}