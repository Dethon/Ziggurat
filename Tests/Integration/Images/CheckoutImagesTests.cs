using System.Formats.Tar;
using Docker.DotNet;
using Docker.DotNet.Models;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.Integration.Images;

// Every checkout of the repository shares one Docker, so what a test starts must be its own checkout's, by
// what is in it: against real builds of a base and an image on it, in checkouts of two files each.
public sealed class CheckoutImagesTests : IAsyncLifetime
{
    private static readonly E2EImageSpec _base = new("checkout-images-test-base", "Base.Dockerfile", ["lib"]);
    private static readonly E2EImageSpec _leaf = new("checkout-images-test-leaf", "Leaf.Dockerfile", ["app"], _base);

    private readonly List<string> _checkouts = [];

    public Task InitializeAsync() => Task.CompletedTask;

    // Whichever was built last, and whoever puts another image under this checkout's name: what is there says
    // what it was built from.
    [Fact]
    public async Task TwoCheckoutsWithDifferentCode_EachRunTheirOwn_EvenUnderTheOthersName()
    {
        var mine = Checkout(lib: "my lib", app: "my app");
        var theirs = Checkout(lib: "their lib", app: "their app");
        await Task.WhenAll(Ensure(mine), Ensure(theirs));
        (await HeldAsync(mine)).ShouldBe("my lib, my app");
        (await HeldAsync(theirs)).ShouldBe("their lib, their app");

        using var docker = new DockerClientBuilder().Build();
        var name = _leaf.ImageNameIn(mine).Split(':');
        await docker.Images.TagImageAsync(
            _leaf.ImageNameIn(theirs), new ImageTagParameters { RepositoryName = name[0], Tag = name[1] });
        (await HeldAsync(mine)).ShouldBe("their lib, their app");

        await Ensure(mine);

        (await HeldAsync(mine)).ShouldBe("my lib, my app");
    }

    // A branch switched to in place: what differs may be older than the last build, or a file that is gone.
    [Theory]
    [InlineData("lib/older.txt", "their lib", "my app")]
    [InlineData("app/extra.txt", "my lib", "their app")]
    public async Task CodeThatChangedWithoutLookingNewer_IsBuiltAgain(string gone, string lib, string app)
    {
        var mine = Checkout(lib: "my lib", app: "my app");
        File.WriteAllText(Path.Combine(mine, gone), "x");
        await Ensure(mine);
        File.Delete(Path.Combine(mine, gone));
        Write(mine, "lib/code.txt", lib);
        Write(mine, "app/code.txt", app);

        await Ensure(mine);

        (await HeldAsync(mine)).ShouldBe($"{lib}, {app}");
        (await FilesAsync(mine)).Keys.ShouldNotContain($"held/{gone}");
    }

    // Its base is built and it waits its turn, as beside another checkout's build: what is edited then is not in
    // the base it is built on.
    [Fact]
    public async Task AnEditToTheBaseBeforeTheImageIsBuilt_IsInItNextTime()
    {
        var mine = Checkout(lib: "my lib", app: "my app");
        Task<bool> first;
        // Waited for, as a build waits: another checkout's run, or this one's own, may be building it.
        using var promptly = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await using (await CheckoutImages.AcquireImageFileLockAsync(_leaf.Name, promptly.Token))
        {
            first = Ensure(mine);
            await Eventually.Until(async () => await ExistsAsync(_base.ImageNameIn(mine)), "its base to be built");
            Write(mine, "lib/code.txt", "my newer lib");
        }

        await first;
        await Ensure(mine);

        (await HeldAsync(mine)).ShouldBe("my newer lib, my app");
    }

    [Fact]
    public async Task TheSameCode_IsNotBuiltAgain()
    {
        var mine = Checkout(lib: "my lib", app: "my app");
        await Ensure(mine);
        using var docker = new DockerClientBuilder().Build();
        var built = (await docker.Images.InspectImageAsync(_leaf.ImageNameIn(mine))).ID;
        Directory.EnumerateFiles(mine, "*", SearchOption.AllDirectories).ToList()
            .ForEach(file => File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(1)));

        (await Ensure(mine)).ShouldBeFalse();

        (await docker.Images.InspectImageAsync(_leaf.ImageNameIn(mine))).ID.ShouldBe(built);
    }

    [Fact]
    public async Task ACheckoutThatIsGone_LeavesNoImages_AndAnotherKeepsItsOwn()
    {
        var gone = Checkout(lib: "old lib", app: "old app");
        var kept = Checkout(lib: "kept lib", app: "kept app");
        await Task.WhenAll(Ensure(gone), Ensure(kept));
        Directory.Delete(gone, recursive: true);

        await Ensure(Checkout(lib: "new lib", app: "new app"));

        // Another test's build may be the one removing them.
        await Eventually.Until(
            async () => !await ExistsAsync(_leaf.ImageNameIn(gone)) && !await ExistsAsync(_base.ImageNameIn(gone)),
            "the gone checkout's images to be removed");
        (await ExistsAsync(_leaf.ImageNameIn(kept))).ShouldBeTrue();
        (await ExistsAsync(_base.ImageNameIn(kept))).ShouldBeTrue();
    }

    public async Task DisposeAsync()
    {
        using var docker = new DockerClientBuilder().Build();
        foreach (var name in _checkouts.SelectMany(c => new[] { _leaf.ImageNameIn(c), _base.ImageNameIn(c) }))
        {
            if (await ExistsAsync(name))
            {
                await docker.Images.DeleteImageAsync(name, new ImageDeleteParameters { Force = true });
            }
        }

        _checkouts.Where(Directory.Exists).ToList().ForEach(c => Directory.Delete(c, recursive: true));
    }

    private static Task<bool> Ensure(string checkout) =>
        CheckoutImages.EnsureAsync(checkout, _leaf, CancellationToken.None);

    // The base by the name its Dockerfile gives it, as every Dockerfile here names base-sdk. Both are FROM
    // scratch, since a build asks the registry what any other image's tag is now.
    private string Checkout(string lib, string app)
    {
        var checkout = Directory.CreateTempSubdirectory("checkout-images-").FullName;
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