using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.Security.Signing;
using Domain.Tools.FileSystem;
using Domain.Tools.HomeAssistant.Vfs;
using Domain.Tools.Scheduling.Vfs;
using Domain.Tools.Sugary.Watches;
using Domain.Tools.Watches;

namespace Domain.Security;

// The writes a later turn acts on, as the agent sees them leave: a schedule.json in the schedules
// mount, a watch.json in the home's watches or Sugary's glucose watches (both at /watchers). What one makes its object do is read off the text the write
// leaves there — a create's content, an edit's edits laid over what the agent read just before, a
// move's file as it was read under its new name — so the agent signs what the turn wrote and never a
// description a server handed it to sign. An edit and a move do rest on what the server answered
// that read with; a server that lies there gets a delegation for its own words with the turn's edit
// on top, and a create gives it nothing to lie about.
public static class DelegatedWrites
{
    // The mounts a watch is written in (both at /watchers), and how each reads its watch.json.
    private static readonly IReadOnlyDictionary<string, Func<string, WatchSpec>> _watches =
        new Dictionary<string, Func<string, WatchSpec>>(StringComparer.Ordinal)
        {
            [HaWatchFileSystem.Name] = HaWatchSpec.Parse,
            [SugaryWatchFileSystem.Name] = GlucoseWatchSpec.Parse
        };

    // Whether a write to this path can leave something a later turn acts on: a schedule's file (or
    // the directory a create or a move names it by), a watch's file. Asked before anything is read.
    public static bool Delegates(string filesystem, string path) => filesystem switch
    {
        ScheduleFileSystem.Name => SchedulePath.Parse(path).Kind is ScheduleNodeKind.ScheduleFile or ScheduleNodeKind.ScheduleDir,
        _ => _watches.ContainsKey(filesystem) && WatchPath.Parse(path).Kind == WatchNodeKind.WatchFile
    };

    // The same for a path as a session's registry resolved it: a union's members are each asked, since
    // the union's own name is none of theirs (/watchers joins the home's watches and Sugary's).
    public static bool Delegates(FileSystemResolution at) => at.Backend is UnionFileSystem union
        ? union.Members.Any(m => Delegates(m.Backend.FilesystemName, at.RelativePath))
        : Delegates(at.Backend.FilesystemName, at.RelativePath);

    // A built app's ask leaves nothing a later turn acts on, and is signed nothing that would: the app's
    // text would otherwise run later as a full turn of the viewer, with the persona, every tool and their
    // memory. A page's own write may (user's decision, 2026-11-28): it is the viewer pressing a button the
    // app shows, no model wrote it, and what it leaves fires as them. So the question is whether the call
    // is an app turn's, never which channel the person was vouched on: a page's, an ask's and a check's
    // identities are all on the apps channel, and so is a fire's that a page's schedule delegated, whose
    // turn is no ask. An app turn is the one turn that answers on the apps channel (it has no topic, and
    // that channel starts app turns alone, AppTurns), and a page's call says it is no turn's
    // (ConversationContext.OutsideATurn), both on the context the agent built for the call.
    public static bool MayBeLeftBy(ConversationContext? writer) =>
        writer is null || writer.OutsideATurn || writer.Origin.ChannelId != AppChannels.Apps;

    // `writer` is the writing turn's context: its agent runs a watch it creates, where it answers is where a
    // watch naming no delivery answers (none for a page's write). A write with none delegates nothing.
    public static DelegatedObject? Of(
        string filesystem, string path, string text, string? existing, ConversationContext? writer, TimeZoneInfo zone) =>
        filesystem switch
        {
            ScheduleFileSystem.Name => ScheduleDelegation.OfWrite(path, text, zone),
            _ when writer is not null && _watches.TryGetValue(filesystem, out var parse) =>
                WatchDelegation.OfWrite(parse, path, text, existing, writer),
            _ => null
        };

    // The file a create over an existing object keeps part of: a watch replaced by a file that names
    // no delivery keeps the watch's own. A schedule cannot be created over another.
    public static bool CreateReadsFirst(string filesystem, bool overwrite) =>
        overwrite && _watches.ContainsKey(filesystem);

    // The file a read before a write answered, as the mount keeps it: the watch mounts number every line
    // they answer the model with, and a watch.json under numbers parses as nothing, so an edit or a
    // replace would describe no watch and its fires would act for nobody.
    public static string FileText(string filesystem, string read) =>
        _watches.ContainsKey(filesystem) ? NumberedRead.TextOf(read) : read;

    // The file a move carries to its new name: a schedule directory's schedule.json. Watches do not move.
    public static string? MovedFile(string filesystem, string sourcePath) =>
        filesystem is ScheduleFileSystem.Name ? $"{sourcePath.TrimEnd('/')}/{SchedulePath.ScheduleFileName}" : null;
}