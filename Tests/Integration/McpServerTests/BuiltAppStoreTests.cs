using Domain.DTOs.Channel;
using McpServerApps.Settings;
using McpServerApps.Store;
using Shouldly;

namespace Tests.Integration.McpServerTests;

public sealed class BuiltAppStoreTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("built-app-store-");

    public void Dispose() => _root.Delete(recursive: true);

    // Every request to an app, every listing and every round of the background timer asks for it, and each
    // was a git process of its own. What a commit holds never changes: with the repository out of reach it
    // still answers, and what the app serves next is read for itself.
    [Fact]
    public async Task PublishedManifest_IsReadOnceACommit_AndTheNextCommitsIsItsOwn()
    {
        var store = new BuiltAppStore(new AppsSettings { StoragePath = _root.FullName, AppsDomain = "apps.test" }, TimeProvider.System);
        var app = await store.CreateAsync("household", new Account("household", "ana"), "jack", "list", Manifest("One"), CancellationToken.None);
        var repository = store.Repository(app);
        var first = store.Serving(app, (await repository.CommitAllAsync("one", CancellationToken.None)).ShouldNotBeNull());
        await File.WriteAllTextAsync(Path.Combine(repository.WorkTree, "app.json"), Manifest("Two"));
        var second = store.Serving(app, (await repository.CommitAllAsync("two", CancellationToken.None)).ShouldNotBeNull());

        (await nameAsync(first)).ShouldBe("One");
        Directory.Move(repository.GitDirectory, repository.GitDirectory + ".away");
        (await nameAsync(first)).ShouldBe("One");
        Directory.Move(repository.GitDirectory + ".away", repository.GitDirectory);
        (await nameAsync(second)).ShouldBe("Two");
        (await nameAsync(first)).ShouldBe("One");

        async Task<string?> nameAsync(BuiltApp served) => (await store.PublishedManifestAsync(served, CancellationToken.None))?.Name;
    }

    // A field given twice is refused as it is written: what is served already goes on being served, on the one it
    // was published with.
    [Fact]
    public async Task PublishedManifest_GivingAFieldTwice_IsServedOnTheLast()
    {
        var store = new BuiltAppStore(new AppsSettings { StoragePath = _root.FullName, AppsDomain = "apps.test" }, TimeProvider.System);
        var app = await store.CreateAsync("household", new Account("household", "ana"), "jack", "list",
            """{"name":"List","accentColor":"#336699","description":"A list.","reads":["/sugary"],"reads":["/timers"]}""", CancellationToken.None);
        var served = store.Serving(app, (await store.Repository(app).CommitAllAsync("one", CancellationToken.None)).ShouldNotBeNull());

        (await store.PublishedManifestAsync(served, CancellationToken.None)).ShouldNotBeNull().Reads.ShouldBe(["/timers"]);
    }

    private static string Manifest(string name) =>
        $$"""{"name":"{{name}}","accentColor":"#336699","description":"A list."}""";
}