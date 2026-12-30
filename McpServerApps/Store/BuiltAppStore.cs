using System.Collections.Concurrent;
using System.Text.Json;
using Domain.Apps;
using Domain.DTOs.Channel;
using McpServerApps.Settings;

namespace McpServerApps.Store;

// What the apps server keeps about a built app beside its repository, never in it: the repository is
// the agent's to write, and who built it, for whom and which commit is served are not.
public sealed record BuiltApp
{
    public required string Id { get; init; }
    public required string Slug { get; init; }
    public required string HouseholdId { get; init; }

    // The person whose turn wrote its app.json first: only their turns see or change it.
    public required Account Author { get; init; }

    // The household agent whose turn created it, which the app reads through later.
    public required string BuildingAgent { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }

    // What the app serves; null until the first publish.
    public string? PublishedCommit { get; init; }

    // Since when it serves that commit (BuiltAppStore.Serving); null for one last published before this was
    // kept, whose commit's own time stands in.
    public DateTimeOffset? ServedSince { get; init; }

    // The commit the shared working files (BuiltAppStore.Shared) were last made; any other than the served one is for
    // WorkingCopies to settle.
    public string? TreeCommit { get; init; }

    // The outside code each published commit's pages were found pinned with at its publish, by commit: all
    // the served policy lets them load from a CDN. A rollback moves only PublishedCommit, so each commit
    // keeps its own; a commit with none recorded loads no outside code.
    public IReadOnlyDictionary<string, PinnedCode> Pinned { get; init; } = new Dictionary<string, PinnedCode>();

    public PinnedCode PinnedAt(string commit) => Pinned.GetValueOrDefault(commit) ?? PinnedCode.None;
}

// The volume: `<storage>/<household>/<id>/` holds an app's metadata (`app.meta.json`), its git
// directory (`git/`), its shared working files (`tree/`), its conversations' own (`copies/`, WorkingCopies), what its
// checks saw (`checks/`), what its pages reported
// (`errors`), how many asks it was sent (`asks`), who turned its notifications on (`choices`),
// how many it sent them (`notified`) and what its script remembers of them (`state`). Repositories are
// named by id, never by slug, so a renamed app keeps its links. Creating, renaming, deleting and publishing run one at a time per
// household, so a quota or a slug is never decided on a listing another call is changing.
public sealed class BuiltAppStore(AppsSettings settings, TimeProvider clock)
{
    private const string MetadataFile = "app.meta.json";
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _households = new(StringComparer.Ordinal);

    // By app id, the last commit's one was read of: what a commit holds never changes, and every request to an
    // app, every listing and every round of the background timer asks.
    private readonly ConcurrentDictionary<string, (string Commit, AppManifest Manifest)> _published = new(StringComparer.Ordinal);

    public AppQuotas Quotas => settings.Quotas;

    public async Task<T> OneAtATimeAsync<T>(string householdId, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = _households.GetOrAdd(householdId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            return await work();
        }
        finally
        {
            gate.Release();
        }
    }

    // The same for what changes one app, handed its record as it stands once the turn comes: the caller's was read
    // before the wait, and written back it would undo a rename or a publish that had the turn in between. `gone`
    // answers for an app deleted in it.
    public Task<T> OneAtATimeAsync<T>(BuiltApp app, Func<BuiltApp, Task<T>> work, Func<T> gone, CancellationToken ct) =>
        OneAtATimeAsync(app.HouseholdId, async () => await FindAsync(app.Id, ct) is { } now ? await work(now) : gone(), ct);

    public async Task<IReadOnlyList<BuiltApp>> ListAsync(string householdId, CancellationToken ct)
    {
        var household = HouseholdDirectory(householdId);
        if (!Directory.Exists(household))
        {
            return [];
        }

        var apps = await Task.WhenAll(Directory.EnumerateDirectories(household)
            .Select(app => Path.Combine(app, MetadataFile))
            .Where(File.Exists)
            .Select(async file =>
            {
                await using var stream = File.OpenRead(file);
                return await JsonSerializer.DeserializeAsync<BuiltApp>(stream, _json, ct);
            }));
        return [.. apps.OfType<BuiltApp>().OrderBy(app => app.Slug, StringComparer.Ordinal)];
    }

    // Every household with a directory here: what the server does for nobody's request goes through them
    // all. What is beside the households has a dotted name.
    public IReadOnlyList<string> Households() =>
        Directory.Exists(Root)
            ? [.. Directory.EnumerateDirectories(Root).Select(Path.GetFileName).OfType<string>().Where(name => !name.StartsWith('.'))]
            : [];

    // An app by its id alone, whichever household holds it: what an app origin's label names.
    public async Task<BuiltApp?> FindAsync(string id, CancellationToken ct)
    {
        if (!BuiltAppId.IsValid(id) || !Directory.Exists(Root))
        {
            return null;
        }

        var file = Directory.EnumerateDirectories(Root)
            .Select(household => Path.Combine(household, id, MetadataFile))
            .FirstOrDefault(File.Exists);
        if (file is null)
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(file);
            return await JsonSerializer.DeserializeAsync<BuiltApp>(stream, _json, ct);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Deleted between finding and reading: no app.
            return null;
        }
    }

    // A deleted app leaves its id behind, so its origin can still say it was removed (AppPages) and
    // no later app is ever handed that origin, with whatever the first left in browsers there.
    public bool IsRemoved(string id) => BuiltAppId.IsValid(id) && File.Exists(Path.Combine(Removed, id));

    // Held by a live app in any household, or by a removed one.
    public bool IdTaken(string id) =>
        IsRemoved(id)
        || (Directory.Exists(Root) && Directory.EnumerateDirectories(Root).Any(household => Directory.Exists(Path.Combine(household, id))));

    public async Task<IReadOnlyList<BuiltApp>> ListAsync(string householdId, Account author, CancellationToken ct) =>
        [.. (await ListAsync(householdId, ct)).Where(app => app.Author == author)];

    // A new app: an id no household's app has, its repository initialised, its manifest written into
    // the working tree, then its metadata — the last step, so a failure leaves no app half-listed.
    public async Task<BuiltApp> CreateAsync(
        string householdId, Account author, string buildingAgent, string slug, string manifest, CancellationToken ct)
    {
        var id = Enumerable.Range(0, 16).Select(_ => BuiltAppId.Mint()).First(candidate => !IdTaken(candidate));
        var app = new BuiltApp
        {
            Id = id,
            Slug = slug,
            HouseholdId = householdId,
            Author = author,
            BuildingAgent = buildingAgent,
            CreatedAt = clock.GetUtcNow()
        };

        var repository = Repository(app);
        await repository.InitAsync(ct);
        await File.WriteAllTextAsync(Path.Combine(repository.WorkTree, AppManifest.FileName), manifest, ct);
        await SaveAsync(app, ct);
        return app;
    }

    // The app as it serves a commit: one it serves already has been served since it first was, so a publish
    // that changed nothing still answers for what people met on it.
    public BuiltApp Serving(BuiltApp app, string commit) =>
        commit == app.PublishedCommit ? app : app with { PublishedCommit = commit, ServedSince = clock.GetUtcNow() };

    public async Task SaveAsync(BuiltApp app, CancellationToken ct)
    {
        var file = Path.Combine(AppDirectory(app), MetadataFile);
        var temp = file + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(app, _json), ct);
        File.Move(temp, file, overwrite: true);
    }

    // The tombstone first, then the metadata, so an app half-deleted by a crash is no longer listed
    // and its id is already kept from every later app.
    public Task DeleteAsync(BuiltApp app)
    {
        var directory = AppDirectory(app);
        Directory.CreateDirectory(Removed);
        File.WriteAllText(Path.Combine(Removed, app.Id), clock.GetUtcNow().ToString("O"));
        File.Delete(Path.Combine(directory, MetadataFile));
        Directory.Delete(directory, recursive: true);
        _published.TryRemove(app.Id, out _);
        return Task.CompletedTask;
    }

    // The manifest the app serves: the served commit's, never the working tree's; none until the first
    // publish, nor for a commit whose manifest no longer reads.
    public async Task<AppManifest?> PublishedManifestAsync(BuiltApp app, CancellationToken ct)
    {
        if (app.PublishedCommit is not { } commit)
        {
            return null;
        }

        if (_published.TryGetValue(app.Id, out var read) && read.Commit == commit)
        {
            return read.Manifest;
        }

        if (await Repository(app).EntryAsync(commit, AppManifest.FileName, ct) is not CommittedEntry.File { Bytes: var json }
            || AppManifest.ParsePublished(System.Text.Encoding.UTF8.GetString(json)) is not AppManifestParse.Valid { Manifest: var manifest })
        {
            return null;
        }

        _published[app.Id] = (commit, manifest);
        return manifest;
    }

    // The app's repository, for what its commits hold: whose working files a call is about is WorkingCopies' to say.
    public AppRepository Repository(BuiltApp app) => Shared(app).Repository;

    // The working files of every conversation that has none of its own.
    public WorkingFiles Shared(BuiltApp app) => FilesIn(app, AppDirectory(app), null);

    // One set of working files, as a directory of the app's holds it. What its checks saw is beside its tree and never
    // in it: there a publish would commit the screenshots and the preview serve them. The mount shows it read-only as
    // `/<slug>/.checks/`. Which of its assertion files have passed as they are (Checks/CheckPasses) is shown nowhere:
    // `./check --failed` is what reads it.
    public WorkingFiles FilesIn(BuiltApp app, string directory, WorkingCopy? copy) =>
        new(new AppRepository(Path.Combine(AppDirectory(app), "git"), Path.Combine(directory, "tree")),
            Path.Combine(directory, "checks"), Path.Combine(directory, "passes"), copy);

    public string CopiesDirectory(BuiltApp app) => Path.Combine(AppDirectory(app), "copies");

    // The runtime errors its pages reported (Serving/AppErrorLog), beside the repository for the same reason,
    // newest first. The mount shows it read-only as `/<slug>/errors`.
    public string ErrorsFile(BuiltApp app) => Path.Combine(AppDirectory(app), "errors");

    // How many asks the app was sent over the last day (Asks/AskCounts), beside the repository for the same
    // reason. Shown nowhere: the cap's refusal says what an app needs of it.
    public string AskCountsFile(BuiltApp app) => Path.Combine(AppDirectory(app), "asks");

    // Who turned the app's notifications on (Notifications/NotificationChoices), beside the repository for
    // the same reason. Shown nowhere: whoever did is nobody else's to list.
    public string ChoicesFile(BuiltApp app) => Path.Combine(AppDirectory(app), "choices");

    // How many notifications each person had from the app over the last day (Notifications/NotificationCounts),
    // apart from who turned them on, so turning notifications off and on lifts no limit.
    public string NotifiedFile(BuiltApp app) => Path.Combine(AppDirectory(app), "notified");

    // What its background script remembers for each person who has its notifications on
    // (Background/BackgroundStates). Shown nowhere, its author included: it holds what a script read as them.
    public string StateFile(BuiltApp app) => Path.Combine(AppDirectory(app), "state");

    // What each person picked in it (ViewerSettings/ViewerSettingsStore). Shown to them alone.
    public string ViewerSettingsFile(BuiltApp app) => Path.Combine(AppDirectory(app), "settings");

    // The repository as a whole: its history, its shared working files and what each conversation's own have beside
    // those, by length and date, as they were copied: how many conversations are at work on an app is none of its size. A
    // check's output, the reported errors, the ask counts, who turned notifications on, the notifications sent, what its
    // script remembers, what people picked and which assertions passed are the server's, bounded by the server, and
    // spend nothing of the app's.
    public long SizeOf(BuiltApp app)
    {
        var shared = Shared(app).Repository;
        var copies = Directory.Exists(CopiesDirectory(app)) ? Directory.GetDirectories(CopiesDirectory(app)) : [];
        return FilesUnder(shared.GitDirectory).Concat(FilesUnder(shared.WorkTree)).Sum(file => file.Length)
               + copies.Select(copy => FilesIn(app, copy, null).Repository.WorkTree)
                   .SelectMany(tree => FilesUnder(tree).Where(file =>
                       !IsSameFile(file, new FileInfo(Path.Combine(shared.WorkTree, Path.GetRelativePath(tree, file.FullName))))))
                   .Sum(file => file.Length);
    }

    // Whatever is gone by the time it is looked at counts for nothing: another conversation may publish, or end its copy,
    // while they are counted.
    private static IEnumerable<FileInfo> FilesUnder(string directory)
    {
        FileSystemInfo[] entries;
        try
        {
            entries = new DirectoryInfo(directory).GetFileSystemInfos();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }

        return entries.SelectMany(entry => entry switch
        {
            DirectoryInfo { LinkTarget: null } => FilesUnder(entry.FullName),
            FileInfo { Exists: true } file => [file],
            _ => (IEnumerable<FileInfo>)[]
        });
    }

    private static bool IsSameFile(FileInfo one, FileInfo other) =>
        other.Exists && one.Length == other.Length && one.LastWriteTimeUtc == other.LastWriteTimeUtc;

    private string Root => Path.GetFullPath(settings.StoragePath);

    // Beside the households, under a name no household id can take (ids carry no dot).
    private string Removed => Path.Combine(Root, ".removed");

    // Where an ask's images wait for the agent (the upload store, AskUploads): beside the households too, and
    // for the same reason under a dotted name; nothing here lists, counts or serves it.
    public static string UploadsIn(string storagePath) => Path.Combine(Path.GetFullPath(storagePath), ".uploads");

    private string AppDirectory(BuiltApp app) => Path.Combine(HouseholdDirectory(app.HouseholdId), app.Id);

    // A household's id is the accounts service's opaque one, taken from a verified token; it is still
    // never trusted to be a single path segment.
    private string HouseholdDirectory(string householdId) =>
        householdId is { Length: > 0 } && householdId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? Path.Combine(Root, householdId)
            : throw new ArgumentException("A household id is letters, digits, '-' and '_'.", nameof(householdId));
}