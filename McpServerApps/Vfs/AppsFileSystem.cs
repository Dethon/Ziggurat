using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.Files;
using Domain.Tools.FileSystem;
using McpServerApps.Asks;
using McpServerApps.Checks;
using McpServerApps.Store;

namespace McpServerApps.Vfs;

// The calling person's built apps as a mount: /apps/<slug>/ is one app's working tree; removing it deletes the
// app. Action files (AppActions) run on the mount itself, no sandbox; `.checks/` and `errors` are the server's,
// read-only. Whose working tree is the calling conversation's workspace's to say (WorkingCopies). A call naming nobody
// is refused rather than shown an empty list.
//   AppsFileSystem.cs           the caller's view, the descriptions, exec
//   AppsFileSystem.Reads.cs     glob, info, read, search, blob reads
//   AppsFileSystem.Writes.cs    create (and creating an app), edit, delete, blob writes
//   AppsFileSystem.MoveCopy.cs  move (and renaming an app), copy
//   AppsFileSystem.Refusals.cs  why a call is refused
//   AppsFileSystem.Nodes.cs     what a path is, and every path an app lists
// CallHouseholdConformanceTests reads this file for the one place the call's token is taken.
public sealed partial class AppsFileSystem(
    BuiltAppStore store, WorkingCopies copies, StorageLimits limits, AppChecks checks, AskModels models, AppErrorLog errors, ArrivingFiles arriving, string appsDomain,
    int maxScriptBytes)
    : FileSystemBackendBase
{
    public const string Name = "apps";

    public const string ChecksOutput = ".checks";

    public const string ErrorsOutput = "errors";

    // The longest slug whose preview label (AppOrigin, a conversation's own) is still one DNS label.
    public const int SlugLength = 40;

    // Never the agent's to write, so a later release can serve them without colliding with a file. A copy
    // of an app leaves them out: the sandbox's app-build does (AppsSkillTests).
    public static readonly IReadOnlyList<string> Reserved = [.. AppActions.Actions, ErrorsOutput, ChecksOutput];

    private Account? _author;
    private ConversationRef? _workspace;
    private string? _agentId;
    private ICallHousehold? _household;
    private string? _callToken;

    private readonly AppActions _actions = new(store, copies, checks, models, errors, appsDomain, maxScriptBytes);

    public override FileSystemBackendBase For(FileSystemCaller caller)
    {
        var view = (AppsFileSystem)MemberwiseClone();
        view._author = Principal.Of(caller.Conversation)?.Account;
        view._workspace = caller.Conversation?.Workspace;
        view._agentId = caller.Conversation?.AgentId;
        view._household = caller.Household;
        view._callToken = caller.CallToken;
        return view;
    }

    public override string FilesystemName => Name;

    // Read on every turn of an agent offered /apps, within the mounts budget; the how is the `apps` skill's.
    public const string MountDescription =
        "The person's own built apps — small read-only web apps, each a git repository served on an origin of "
        + "its own: /apps/<slug>/ is one app's working tree, and writing its app.json creates it. Building, "
        + "checking, publishing, rolling back and reading its errors are in the `apps` skill, not here.";

    public override string DescribeMount => MountDescription;

    public override string DescribeCreate =>
        "Write a text file into an app's working tree. /<slug>/app.json creates the app (its manifest: "
        + "name, shortName?, accentColor, description, root?, reads?, connect?), checked whole before it is kept.";

    public override string DescribeEdit =>
        "Edit a text file of an app's working tree by an ordered list of replacements; app.json is checked "
        + "whole before the edit is kept.";

    public override string DescribeDelete =>
        "Delete a file or directory of an app's working tree; deleting /<slug> deletes the whole app, refused while "
        + "the household shares it as a space.";

    public override string DescribeMove =>
        "Move or rename within one app's working tree; moving /<slug> to /<new-slug> renames the app, "
        + "and its old links keep working.";

    public override string DescribeCopy =>
        "Copy a file or directory into one of the person's apps, from the same app or another of theirs.";

    public override string DescribeExec => AppActions.Describe;

    public override async Task<FsResult<FsExecResult>> ExecAsync(string path, string command, int? timeoutSeconds, CancellationToken ct)
    {
        if (_author is null)
        {
            return Nobody<FsExecResult>();
        }

        var app = await ResolveAsync(path, ct) switch
        {
            AppNode.AppDirectory { App: var dir } => dir,
            AppNode.Action { App: var owner } => owner,
            _ => null
        };
        if (app is null)
        {
            return Fail<FsExecResult>(ToolError.Codes.UnsupportedOperation,
                $"exec runs an app's actions in its directory, /<slug>: {string.Join(", ", AppActions.Actions.Select(action => $"./{action}"))} (got '{path}').");
        }

        var line = ActionLine.Read(command);
        return line.Problem is { } unread
            ? AppActions.Unread(path, unread)
            : await _actions.RunAsync(app, path, WithoutDotSlash(line.Words.FirstOrDefault("")), [.. line.Words.Skip(1)],
                new AppActions.Caller(_workspace!, _agentId, _household, _callToken), ct);
    }
}