using System.Collections.Concurrent;
using System.Text.Json;
using Domain.Apps;
using Domain.DTOs.Channel;
using Domain.Tools.Files;

namespace McpServerApps.Store;

// Whose files of an app a call reads and changes, so that several conversations can change one app at once.
//
// - The shared files (BuiltAppStore.Shared) are what a conversation that changed nothing sees. Once the app is published
//   they are the served commit's, and only this server writes them. Until then there is no version to make a copy of, so
//   they are everybody's working files.
// - A conversation's first change to a published app makes its working copy, `copies/<name>/`, which it then works in at
//   the same paths until it publishes (Publish), goes back to the served version or is deleted (End).
//
// Two turns are taken here, always in this order: the household's (BuiltAppStore.OneAtATimeAsync), for what makes, ends
// or publishes files, then the files' own, which every write to them takes too, so that none lands in files that were
// just committed and are about to go.
public sealed class WorkingCopies(BuiltAppStore store, TimeProvider clock)
{
    private const string RecordFile = "copy.json";
    private const string SharedFiles = "";
    private const string BeforeCopies = "Unpublished working files, from before each conversation had its own";

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly ConcurrentDictionary<(string App, string Name), SemaphoreSlim> _turns = new();

    public Task<WorkingFiles> SeenByAsync(BuiltApp app, ConversationRef conversation, CancellationToken ct) =>
        SeenAsync(app, WorkingCopyName.Of(conversation), ct);

    // By a copy's name, null for the shared files alone. Never asked by whoever has the household's turn.
    public async Task<WorkingFiles> SeenAsync(BuiltApp app, string? name, CancellationToken ct) =>
        name is not null && await ReadAsync(app, name, ct) is { } copy ? FilesOf(app, copy)
        : IsSettled(app) ? store.Shared(app)
        : await store.OneAtATimeAsync(app, async now => store.Shared(await SettledAsync(now, ct)), () => store.Shared(app), ct);

    // Every copy of an app that is still there, the last changed first.
    public async Task<IReadOnlyList<(WorkingCopy Copy, DateTimeOffset ChangedAt)>> ListAsync(BuiltApp app, CancellationToken ct)
    {
        var directory = store.CopiesDirectory(app);
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var copies = await Task.WhenAll(Directory.EnumerateDirectories(directory)
            .Select(async copy => (Copy: await ReadAsync(app, Path.GetFileName(copy), ct), Record: Path.Combine(copy, RecordFile))));
        return
        [
            .. copies.Where(copy => copy.Copy is not null)
                .Select(copy => (copy.Copy!, ChangedAt: new DateTimeOffset(File.GetLastWriteTimeUtc(copy.Record), TimeSpan.Zero)))
                .OrderByDescending(copy => copy.ChangedAt)
        ];
    }

    // One change of a conversation's, in files that are its own to change: a copy is made for the first. A change that
    // changed nothing leaves none made for it, or a refused edit would hold its conversation to a version nobody serves
    // any more. `gone` answers for an app deleted meanwhile.
    public async Task<T> ChangeAsync<T>(
        BuiltApp app, ConversationRef conversation, Func<WorkingFiles, Task<(T Answer, bool Changed)>> change, Func<T> gone, CancellationToken ct)
    {
        using var held = await HeldToChangeAsync(app, conversation, ct);
        if (held is null)
        {
            return gone();
        }

        var changed = false;
        try
        {
            (var answer, changed) = await change(held.Files);
            return answer;
        }
        finally
        {
            if (!changed && held.IsNew)
            {
                End(held);
            }
            else if (changed && held.Files.Copy is { } copy && RecordOf(held.App, copy.Name) is var record && File.Exists(record))
            {
                File.SetLastWriteTimeUtc(record, clock.GetUtcNow().UtcDateTime);
            }
        }
    }

    private async Task<HeldFiles?> HeldToChangeAsync(BuiltApp app, ConversationRef conversation, CancellationToken ct)
    {
        var name = WorkingCopyName.Of(conversation);
        var turn = await TurnAsync(app, name, ct);
        if (await ReadAsync(app, name, ct) is { } copy)
        {
            return new HeldFiles(app, FilesOf(app, copy), turn);
        }

        turn.Dispose();
        return await store.OneAtATimeAsync<HeldFiles?>(app, async now => await HoldToChangeAsync(now, conversation, ct), () => null, ct);
    }

    // For whoever has the household's turn: this conversation's files as it sees them, and nothing written to them until
    // they are let go. A conversation with no copy holds the shared ones.
    public async Task<HeldFiles> HoldAsync(BuiltApp now, ConversationRef conversation, CancellationToken ct)
    {
        var app = await SettledAsync(now, ct);
        var name = WorkingCopyName.Of(conversation);
        var turn = await TurnAsync(app, name, ct);
        if (await ReadAsync(app, name, ct) is { } copy)
        {
            return new HeldFiles(app, FilesOf(app, copy), turn);
        }

        turn.Dispose();
        return new HeldFiles(app, store.Shared(app), await TurnAsync(app, SharedFiles, ct));
    }

    // Another conversation's own files, by their name, and nothing written to them until they are let go: none where it has
    // none. Two sets are held at once here alone, by whoever has the household's turn.
    public async Task<HeldFiles?> HoldNamedAsync(BuiltApp now, string name, CancellationToken ct)
    {
        var turn = await TurnAsync(now, name, ct);
        if (await ReadAsync(now, name, ct) is { } copy)
        {
            return new HeldFiles(now, FilesOf(now, copy), turn);
        }

        turn.Dispose();
        return null;
    }

    // As HoldAsync, of files that are this conversation's to change: a copy, made now where it has none.
    public async Task<HeldFiles> HoldToChangeAsync(BuiltApp now, ConversationRef conversation, CancellationToken ct)
    {
        var held = await HoldAsync(now, conversation, ct);
        if (held.Files.Copy is not null || held.App.PublishedCommit is not { } served)
        {
            return held;
        }

        held.Dispose();
        var name = WorkingCopyName.Of(conversation);
        var turn = await TurnAsync(held.App, name, ct);
        try
        {
            return new HeldFiles(held.App, await MadeAsync(held.App, new WorkingCopy { Name = name, Conversation = conversation, Base = served }, ct), turn)
            {
                IsNew = true
            };
        }
        catch
        {
            Remove(held.App, name);
            turn.Dispose();
            throw;
        }
    }

    // What was committed from these files is what is served: they become the shared ones, with what their checks saw, and
    // their conversation has none of its own. For whoever holds them and has saved the app as serving that commit.
    public async Task<BuiltApp> PublishedAsync(HeldFiles held, BuiltApp serving)
    {
        if (held.Files.Copy is { } copy)
        {
            var shared = store.Shared(serving);
            // Renamed, not written again: these are the files that were committed. No copy from the first line on: what a
            // server stopped at any other leaves, SettledAsync makes the served commit's.
            File.Delete(RecordOf(serving, copy.Name));
            Directory.Move(shared.Repository.WorkTree, Path.Combine(DirectoryOf(serving, copy.Name), "retired"));
            Directory.Move(held.Files.Repository.WorkTree, shared.Repository.WorkTree);
            Remove(serving, copy.Name);
        }

        var settled = serving with { TreeCommit = serving.PublishedCommit };
        await store.SaveAsync(settled, CancellationToken.None);
        return settled;
    }

    // These files no longer are their conversation's, which sees the shared ones again.
    public void End(HeldFiles held)
    {
        if (held.Files.Copy is { } copy)
        {
            Remove(held.App, copy.Name);
        }
    }

    public async Task<WorkingFiles> SaveAsync(BuiltApp app, WorkingCopy copy, CancellationToken ct)
    {
        var file = RecordOf(app, copy.Name);
        await File.WriteAllTextAsync(file + ".tmp", JsonSerializer.Serialize(copy, _json), ct);
        File.Move(file + ".tmp", file, overwrite: true);
        return FilesOf(app, copy);
    }

    private static bool IsSettled(BuiltApp app) => app.PublishedCommit is null || app.TreeCommit == app.PublishedCommit;

    // The shared files made the served commit's where they are not: a rollback, a server that stopped as it published, or
    // one from before there were copies, whose unpublished work is kept as a commit. For whoever has the household's turn.
    public async Task<BuiltApp> SettledAsync(BuiltApp app, CancellationToken ct)
    {
        if (IsSettled(app))
        {
            return app;
        }

        var served = app.PublishedCommit!;
        var shared = store.Shared(app).Repository;
        await (Directory.Exists(shared.WorkTree)
            ? shared.RestoreAsync(served, BeforeCopies, served, ct)
            : shared.CheckOutAsync(served, ct));
        var settled = app with { TreeCommit = served };
        await store.SaveAsync(settled, ct);
        return settled;
    }

    // Its record last: files without one are no copy yet, or were one when this server stopped.
    private async Task<WorkingFiles> MadeAsync(BuiltApp app, WorkingCopy copy, CancellationToken ct)
    {
        Remove(app, copy.Name);
        var files = FilesOf(app, copy);
        var shared = store.Shared(app);
        CopyWhole(shared.Repository.WorkTree, files.Repository.WorkTree, ct);
        if (File.Exists(shared.PassesFile))
        {
            File.Copy(shared.PassesFile, files.PassesFile);
        }

        if (Directory.Exists(shared.LatestCheck))
        {
            CopyWhole(shared.LatestCheck, files.LatestCheck, ct);
        }

        return await SaveAsync(app, copy, ct);
    }

    // With each file's date: what is of the same length and date as the shared one's is the same file, which an app's
    // size counts once (BuiltAppStore.SizeOf).
    private static void CopyWhole(string from, string to, CancellationToken ct)
    {
        Directory.CreateDirectory(to);
        foreach (var entry in new DirectoryInfo(from).EnumerateFileSystemInfos().Where(entry => !ArrivingFiles.IsOne(entry.Name)))
        {
            ct.ThrowIfCancellationRequested();
            var place = Path.Combine(to, entry.Name);
            switch (entry)
            {
                case { LinkTarget: { } target }:
                    File.CreateSymbolicLink(place, target);
                    break;
                case DirectoryInfo:
                    CopyWhole(entry.FullName, place, ct);
                    break;
                default:
                    File.Copy(entry.FullName, place);
                    break;
            }
        }
    }

    private async Task<WorkingCopy?> ReadAsync(BuiltApp app, string name, CancellationToken ct)
    {
        try
        {
            return JsonSerializer.Deserialize<WorkingCopy>(await File.ReadAllTextAsync(RecordOf(app, name), ct), _json);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    // Its record first: from then on it is no copy, whatever is left of it.
    private void Remove(BuiltApp app, string name)
    {
        var directory = DirectoryOf(app, name);
        if (Directory.Exists(directory))
        {
            File.Delete(RecordOf(app, name));
            Directory.Delete(directory, recursive: true);
        }
    }

    private WorkingFiles FilesOf(BuiltApp app, WorkingCopy copy) => store.FilesIn(app, DirectoryOf(app, copy.Name), copy);

    private string DirectoryOf(BuiltApp app, string name) => Path.Combine(store.CopiesDirectory(app), name);

    private string RecordOf(BuiltApp app, string name) => Path.Combine(DirectoryOf(app, name), RecordFile);

    private async Task<IDisposable> TurnAsync(BuiltApp app, string name, CancellationToken ct)
    {
        var turn = _turns.GetOrAdd((app.Id, name), _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct);
        return new Turn(turn);
    }

    private sealed class Turn(SemaphoreSlim turn) : IDisposable
    {
        private int _over;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _over, 1) == 0)
            {
                turn.Release();
            }
        }
    }
}

// Files nothing else is written to until these are let go, of the app as it stood when they were taken.
public sealed class HeldFiles(BuiltApp app, WorkingFiles files, IDisposable turn) : IDisposable
{
    public BuiltApp App => app;

    public WorkingFiles Files => files;

    // Made for whoever holds them, who may have nothing to change after all.
    public bool IsNew { get; init; }

    public void Dispose() => turn.Dispose();
}