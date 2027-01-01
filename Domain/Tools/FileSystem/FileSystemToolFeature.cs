using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Outposts;
using Domain.Prompts;
using Domain.Security;
using Domain.Tools.FileSystem.Bridge;
using Microsoft.Extensions.AI;

namespace Domain.Tools.FileSystem;

public class FileSystemToolFeature(
    IVirtualFileSystemRegistry registry, ReadImageSupport? readImages = null, IVfsBridge? bridge = null)
    : IDomainToolFeature
{
    private const string Feature = "filesystem";

    // The name the model can actually call, built once here so a prompt that teaches a call can
    // interpolate it instead of spelling the prefix — or, as the timers skill did, interpolating
    // the bare leaf and teaching a tool that does not exist.
    public static string Callable(string toolName) => $"domain__{Feature}__{toolName}";

    // The keys the feature config can enable, derived from the operations that have a domain tool
    // — so a new operation appears here as soon as it is added to the one list.
    public static readonly IReadOnlySet<string> AllToolKeys = FileSystemOperations.All
        .Where(o => o.ToolKey is not null)
        .Select(o => o.ToolKey!)
        // No operation of a mount's: showing a file is a read handed to the person, not the model.
        .Append(VfsFileShowTool.Key)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    // The mounts section's words and claims are its document's (Sections/filesystem_mounts.md); what
    // is generated here is only what the registry a session actually has decides — which mounts,
    // which machines, which parts of the words apply.
    private static readonly PromptDocument _document = PromptDocuments.Section(PromptManifest.FilesystemMounts);

    private static readonly PromptTemplate _section = _document.Template("mounts", "machines", "shell", "reach");

    private static readonly PromptTemplate _machines = _document.Part("machines", "scheme", "list");

    private static readonly PromptTemplate _shell = _document.Part("shell", "sandbox", "kept_out", "places", "rerouted");

    private static readonly PromptTemplate _keptOut = _document.Part("kept-out", "mount");

    private static readonly PromptTemplate _rerouted = _document.Part("rerouted", "exec_mounts");

    private static readonly PromptTemplate _occupiedPlace = _document.Part("occupied-place", "mount", "path");

    private static readonly string _reachInACommand = _document.Part("reach-in-a-command").Fill();

    private static readonly string _reachByCopy = _document.Part("reach-by-copy").Fill();

    public static readonly PromptClaim PathStartsAtAMount =
        _document.Claim("mounts.path-starts-at-a-mount");

    public static readonly PromptClaim CapabilitiesAreAdvertised =
        _document.Claim("mounts.capabilities-are-advertised");

    public static readonly PromptClaim AnEnvelopeIsDataNotAReasonToRetry =
        _document.Claim("mounts.an-envelope-is-data-not-a-reason-to-retry");

    public static readonly PromptClaim ExecWorkGoesWhereExecLives =
        _document.Claim("mounts.exec-work-goes-where-exec-lives");

    public static readonly PromptClaim TransferIsOneCall =
        _document.Claim("mounts.transfer-is-one-call");

    public static readonly PromptClaim AnUnmountedPathIsAnswered =
        _document.Claim("mounts.an-unmounted-path-is-answered");

    public static readonly PromptClaim AnOutpostIsNeverInTheSandbox =
        _document.Claim("mounts.an-outpost-is-never-in-the-sandbox");

    public string FeatureName => Feature;

    // Each tool's leaf name against the key the feature config enables it by, read off the one list,
    // so the exec bridge can ask whether this session offers the tool an operation stands for.
    private static readonly IReadOnlyDictionary<string, string> _keysByName = FileSystemOperations.All
        .Where(o => o.ToolKey is not null && o.Capability is not null)
        .ToDictionary(o => o.Capability!, o => o.ToolKey!, StringComparer.Ordinal);

    // Whether a session whose filesystem feature enables these tool keys offers a tool, by its name: what
    // the exec bridge and a built app's reads ask before an operation stands in for the tool. Null
    // enables every tool.
    public static Func<string, bool> Offers(IReadOnlySet<string>? enabledTools) => name =>
        enabledTools is null || (_keysByName.TryGetValue(name, out var key) && enabledTools.Contains(key));

    public string? Prompt => BuildPrompt();

    public IEnumerable<AIFunction> GetTools(FeatureConfig config)
    {
        // Each tool beside what a call to it touches, read off the call's own path arguments by
        // the names the tool's method gives them: what lets two calls of one message run at once
        // or makes the later wait for the earlier (CallFootprint).
        var touched = new FileSystemFootprint(registry);
        var offered = Offers(config.EnabledTools);
        var reach = ExecReach.Over(registry, reroutes: bridge is not null);
        // Each write beside whether it lands where a later turn acts on it (a schedule, a watch), read off the
        // path argument it writes, for a turn that may leave none (a built app's ask).
        StartsLaterTurns writing(string pathArgument) => new(call =>
            CallArguments.Text(call, pathArgument) is { } path
            && registry.Resolve(path).TryGetValue(out var at, out _)
            && DelegatedWrites.Delegates(at));
        // Each call that changes a mount beside whether its mount has the person asked about it each time, read off
        // every path it changes: a move's source as much as its destination. `asked`: the call as that mount would be
        // handed it, by its path there.
        AskedEachTime changing(Func<string, IReadOnlyDictionary<string, object?>, AskedCall> asked, params string[] pathArguments)
        {
            IEnumerable<string> paths(IReadOnlyDictionary<string, object?> call) =>
                pathArguments.Select(name => CallArguments.Text(call, name)).OfType<string>();
            return new AskedEachTime(
                call => paths(call).Any(path => AskedEachTimeCalls.OnChange(registry, path)),
                (call, caller, ct) => AskedEachTimeCalls.PreviewChangeAsync(registry, paths(call), at => asked(at, call), caller, ct));
        }
        var running = new AskedEachTime(call =>
            reach.WorkingDirectory(CallArguments.Text(call, "path")) is { } path
            && AskedEachTimeCalls.OnCommand(registry, path, CallArguments.Text(call, "command") ?? "", RunsInSandbox),
            (call, caller, ct) => AskedEachTimeCalls.PreviewCommandAsync(
                registry, reach.WorkingDirectory(CallArguments.Text(call, "path")) ?? "", CallArguments.Text(call, "command") ?? "", caller, ct));
        var tools = new (string Key, Func<AIFunction> Factory, Func<IReadOnlyDictionary<string, object?>, CallFootprint> Footprint)[]
        {
            (VfsFileReadTool.Key, () => AIFunctionFactory.Create(new VfsFileReadTool(registry, readImages).RunAsync, name: $"domain__{Feature}__{VfsFileReadTool.Name}"),
                call => touched.Reading(call, "filePath")),
            (VfsFileShowTool.Key, () => AIFunctionFactory.Create(new VfsFileShowTool(registry, readImages).RunAsync, name: $"domain__{Feature}__{VfsFileShowTool.Name}"),
                call => touched.Reading(call, "filePath")),
            (VfsTextCreateTool.Key, () => AskedEachTime.Carried(StartsLaterTurns.Carried(AIFunctionFactory.Create(
                new VfsTextCreateTool(registry).RunAsync,
                new AIFunctionFactoryOptions
                {
                    Name = $"domain__{Feature}__{VfsTextCreateTool.Name}",
                    ConfigureParameterBinding = parameter => parameter.Name == "content"
                        ? new AIFunctionFactoryOptions.ParameterBindingOptions
                        {
                            BindParameter = (_, args) =>
                                TextArg.Coerce(args.TryGetValue("content", out var raw) ? raw : null)
                        }
                        : default
                }), writing("filePath")),
                changing((at, call) => new AskedCall(FileSystemOperations.Create, at)
                {
                    Content = TextArg.Coerce(call.GetValueOrDefault("content")),
                    Overwrite = CallArguments.Text(call, "overwrite") is { } over && bool.TryParse(over, out var overwrites) && overwrites
                }, "filePath")),
                call => touched.Changing(call, "filePath")),
            (VfsTextEditTool.Key, () => AskedEachTime.Carried(StartsLaterTurns.Carried(AIFunctionFactory.Create(
                new VfsTextEditTool(registry).RunAsync,
                new AIFunctionFactoryOptions
                {
                    Name = $"domain__{Feature}__{VfsTextEditTool.Name}",
                    ConfigureParameterBinding = parameter => parameter.Name == "edits"
                        ? new AIFunctionFactoryOptions.ParameterBindingOptions
                        {
                            BindParameter = (_, args) =>
                                TextArg.CoerceEdits(args.TryGetValue("edits", out var raw) ? raw : null)
                        }
                        : default
                }), writing("filePath")),
                changing((at, call) => new AskedCall(FileSystemOperations.Edit, at)
                {
                    Edits = TextArg.CoerceEdits(call.GetValueOrDefault("edits"))
                }, "filePath")),
                call => touched.Changing(call, "filePath")),
            // These two descriptions interpolate the walk budgets, so they cannot live in a
            // [Description] attribute and are handed to the factory here instead.
            (VfsGlobFilesTool.Key, () => AIFunctionFactory.Create(
                new VfsGlobFilesTool(registry).RunAsync,
                new AIFunctionFactoryOptions
                {
                    Name = $"domain__{Feature}__{VfsGlobFilesTool.Name}",
                    Description = VfsGlobFilesTool.ToolDescription
                }),
                call => touched.Reading(call, "basePath")),
            (VfsTextSearchTool.Key, () => AIFunctionFactory.Create(
                new VfsTextSearchTool(registry).RunAsync,
                new AIFunctionFactoryOptions
                {
                    Name = $"domain__{Feature}__{VfsTextSearchTool.Name}",
                    Description = VfsTextSearchTool.ToolDescription
                }),
                call => touched.Reading(call, "path")),
            (VfsMoveTool.Key, () => AskedEachTime.Carried(StartsLaterTurns.Carried(
                    AIFunctionFactory.Create(new VfsMoveTool(registry).RunAsync, Moving()),
                    writing("destinationPath")), changing((at, _) => new AskedCall(FileSystemOperations.Move, at), "sourcePath", "destinationPath")),
                call => touched.Changing(call, "sourcePath", "destinationPath")),
            (VfsCopyTool.Key, () => AskedEachTime.Carried(StartsLaterTurns.Carried(
                    AIFunctionFactory.Create(new VfsCopyTool(registry).RunAsync, name: $"domain__{Feature}__{VfsCopyTool.Name}"),
                    writing("destinationPath")), changing((at, _) => new AskedCall(FileSystemOperations.Copy, at), "destinationPath")),
                call => touched.Reading(call, "sourcePath").And(touched.Changing(call, "destinationPath"))),
            (VfsRemoveTool.Key, () => AskedEachTime.Carried(
                    AIFunctionFactory.Create(new VfsRemoveTool(registry).RunAsync, name: $"domain__{Feature}__{VfsRemoveTool.Name}"),
                    changing((at, _) => new AskedCall(FileSystemOperations.Delete, at), "path")),
                call => touched.Changing(call, "path")),
            // Carries where each call would run, read off this session's mounts, for the exec screen.
            (VfsExecTool.Key, () => AskedEachTime.Carried(ExecReach.Carried(
                AIFunctionFactory.Create(
                    new VfsExecTool(registry, bridge, offered).CallAsync,
                    new AIFunctionFactoryOptions
                    {
                        Name = $"domain__{Feature}__{VfsExecTool.Name}",
                        Description = ShellReachesMounts
                            ? $"{VfsExecTool.ToolDescription}\n{VfsExecTool.BridgedDescription}"
                            : VfsExecTool.ToolDescription
                    }),
                reach), running),
                call => touched.Executing(reach, call)),
            (VfsFileInfoTool.Key, () => AIFunctionFactory.Create(new VfsFileInfoTool(registry, readImages).RunAsync, name: $"domain__{Feature}__{VfsFileInfoTool.Name}"),
                call => touched.Reading(call, "path")),
            (VfsQueryTool.Key, () => AIFunctionFactory.Create(new VfsQueryTool(registry).RunAsync, name: $"domain__{Feature}__{VfsQueryTool.Name}"),
                call => touched.Reading(call, "path")),
        };

        // Every tool through the one wrapper that says what is beside a path that is not there (NearbyNames), and
        // the one a turn whose writes are made nowhere needs (MockedWrites), so no tool knows whether its call is
        // mocked and none can be offered unmocked to such a turn.
        return tools
            .Where(t => config.EnabledTools is null || config.EnabledTools.Contains(t.Key))
            .Select(t => FootprintDeclaration.Declared(
                MockedWrites.Carried(NearbyNames.Carried(t.Factory(), t.Key, registry, offered), registry), t.Footprint));
    }

    // `where` is offered to a session with a mount that answers it, which the description names, and to no other.
    private AIFunctionFactoryOptions Moving()
    {
        var answering = (registry.GetMounts() ?? []).Where(mount => mount.MoveTable is not null).ToList();
        return new AIFunctionFactoryOptions
        {
            Name = $"domain__{Feature}__{VfsMoveTool.Name}",
            Description = answering.Count == 0
                ? VfsMoveTool.ToolDescription
                : $"{VfsMoveTool.ToolDescription}\n{VfsMoveTool.OnWhere(answering)}",
            // Bound all the same: a call that gives one is refused for it, never made without it.
            ConfigureParameterBinding = parameter => parameter.Name == "where" && answering.Count == 0
                ? new AIFunctionFactoryOptions.ParameterBindingOptions
                {
                    ExcludeFromSchema = true,
                    BindParameter = (_, arguments) => CallArguments.Text(arguments, "where")
                }
                : default
        };
    }

    // Whether a command on the mount a path is on runs in the session's sandbox rather than on the mount (VfsExecTool).
    private bool RunsInSandbox(string path) =>
        bridge is not null
        && registry.Resolve(path).TryGetValue(out var at, out _)
        && ExecReach.SandboxFor(registry.GetMounts(), at.MountPoint) is not null;

    // Whether this session's sandbox commands see its other mounts: a sandbox, and a bridge to serve
    // them through.
    private bool ShellReachesMounts => bridge is not null && ShellSection(registry.GetMounts()).Length > 0;

    // What a sandbox command reaches of the session's other mounts, and where. Static so the prompt
    // snapshots can build it from sample mounts exactly as a session builds it from live ones.
    public static string ShellSection(IReadOnlyList<FileSystemMount> mounts)
    {
        var sandbox = ExecReach.Sandbox(mounts);
        var served = mounts.Where(VfsCall.IsServed).ToList();
        if (sandbox is null || served.Count == 0)
        {
            return "";
        }

        var occupied = sandbox.OccupiedNames ?? [];
        var places = string.Join(", ", served.Select(m => occupied.Contains(ServedMount.NameOf(m.MountPoint))
            ? _occupiedPlace.Fill(("mount", m.MountPoint), ("path", ServedMount.PathOf(m.MountPoint)))
            : $"`{m.MountPoint}`"));
        // Every served mount is rerouted, but only the ones that offer `exec` are named: those are
        // the mounts the model is told it can exec on, so they are the ones whose exec moved.
        var offeringExec = served.Where(m => m.Capabilities.Contains(VfsExecTool.Name)).Select(m => $"`{m.MountPoint}`").ToList();
        var rerouted = offeringExec.Count == 0
            ? ""
            : " " + _rerouted.Fill(("exec_mounts", string.Join(", ", offeringExec)));

        var keptOut = string.Concat(mounts.Where(m => !m.ReachedByCommands).Select(m => $" {_keptOut.Fill(("mount", m.MountPoint))}"));

        return _shell.Fill(
            ("sandbox", sandbox.MountPoint), ("kept_out", keptOut), ("places", places), ("rerouted", rerouted));
    }

    private string? BuildPrompt()
    {
        var mounts = registry.GetMounts();
        if (mounts.Count == 0)
        {
            return null;
        }

        var machines = MachinesSection(mounts);
        var shell = ShellReachesMounts ? ShellSection(mounts) : "";
        return _section.Fill(
            ("mounts", string.Join("\n", mounts.Where(m => !IsMachine(m)).Select(FormatMount))),
            ("machines", machines.Length > 0 ? $"\n{machines}\n" : ""),
            ("shell", shell.Length > 0 ? $"\n{shell}\n" : ""),
            ("reach", shell.Length > 0 ? _reachInACommand : _reachByCopy));
    }

    // The outposts among a session's mounts, under a heading that says what they are, or nothing
    // when there are none. Listed beside the vault, a machine read as one more branch of the tree,
    // and a person's own computer is the last place a guess about where a file lives should land.
    // Public so the prompt snapshots show these words rather than a fixture's paraphrase of them.
    public static string MachinesSection(IEnumerable<FileSystemMount> mounts)
    {
        var machines = mounts.Where(IsMachine).ToList();
        return machines.Count == 0
            ? ""
            : _machines.Fill(
                ("scheme", OutpostMountPoint.Scheme),
                ("list", string.Join("\n", machines.Select(FormatMount))));
    }

    private static bool IsMachine(FileSystemMount mount) => OutpostMountPoint.Addresses(mount.MountPoint);

    private static string FormatMount(FileSystemMount mount)
    {
        var line = $"- `{mount.MountPoint}` — {mount.Description}"
                   + (mount.MoveTable is { } table ? $"\n  - `where` of {Callable(VfsMoveTool.Name)} picks by its table `{table}`" : "");
        return mount.Capabilities.Count > 0
            // Spelled as the model calls them: listed bare, the line taught a tool named
            // `file_read`, and a model called exactly that before the not-found reply sent it
            // to the real name.
            ? $"{line}\n  - operations: {string.Join(", ", mount.Capabilities.Select(Callable))}"
            : line;
    }
}