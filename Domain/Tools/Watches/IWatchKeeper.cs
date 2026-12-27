using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.FileSystem;

namespace Domain.Tools.Watches;

// Who holds the watches one mount shows, and what of them is a caller's to see and to set: the home, whose
// watches are its automations, and Sugary, whose watches it judges itself (docs/adr/0038). WatchFileSystem is
// everything between a path and one of these.
//
// Every call names its caller, so a keeper holds nothing of one: one instance serves every call. A refusal is the
// keeper's own answer, in its own words.
public interface IWatchKeeper<TSpec, TWatch>
    where TSpec : WatchSpec
    where TWatch : class, IKeptWatch<TSpec>
{
    // The skill that teaches this keeper's watch.json, which a refused file sends the model to.
    string Skill { get; }

    // What a watch is where it is kept, which both its files are rendered from: a refused write says so.
    string Original { get; }

    // Reads a file as it is written. Throws WatchSpecException for text that is no watch of this keeper's.
    TSpec Parse(string content);

    // The ids of the watches the caller may see. A keeper that cannot tell fails: beside the other members of
    // /watchers an empty answer would read as "none here".
    Task<FsResult<IReadOnlyList<string>>> ListAsync(FileSystemCaller caller, CancellationToken ct);

    Task<FsResult<WatchFound<TWatch>>> FindAsync(FileSystemCaller caller, string id, CancellationToken ct);

    // What the keeper knows of the watch and its file does not say.
    Task<FsResult<JsonObject>> StatusAsync(FileSystemCaller caller, TWatch watch, CancellationToken ct);

    // Judges the write and keeps it, with the delegation the caller's write carried.
    Task<FsResult<WatchWritten>> WriteAsync(FileSystemCaller caller, WatchWrite<TSpec, TWatch> write, CancellationToken ct);

    Task<FsResult<WatchRemoved>> RemoveAsync(FileSystemCaller caller, TWatch watch, CancellationToken ct);
}

// What an id is to a caller.
public abstract record WatchFound<TWatch>
{
    private WatchFound() { }

    public sealed record Kept(TWatch Watch) : WatchFound<TWatch>;

    // Nobody's: a new watch may take it.
    public sealed record Free : WatchFound<TWatch>;

    // Taken by a watch that is not the caller's to see: they may know that and nothing more of it.
    public sealed record OutOfView : WatchFound<TWatch>;
}

// `Spec` is the file as written, with the delivery and the user it leaves out taken from the watch it `Replaces`
// (null for a new one). A user still null is the keeper's to name, as the writer it knows.
public sealed record WatchWrite<TSpec, TWatch>(string Id, TSpec Spec, string AgentId, TWatch? Replaces)
    where TSpec : WatchSpec
    where TWatch : class, IKeptWatch<TSpec>;

// `Note` is what the writer should know of a watch that was kept, but not quite as asked.
public sealed record WatchWritten(string? Note = null);

public sealed record WatchRemoved(string Message);