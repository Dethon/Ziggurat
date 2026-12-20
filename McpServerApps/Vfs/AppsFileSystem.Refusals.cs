using Domain.Apps;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using McpServerApps.Store;

namespace McpServerApps.Vfs;

public sealed partial class AppsFileSystem
{
    // A registered agent resolves for its owner alone, so nobody else could read through it (apps.md).
    private async Task<FsResult<T>?> ManifestRefusalAsync<T>(string manifest, CancellationToken ct) where T : class
    {
        if (_household is null || _agentId is null
            || !(await _household.AgentNamesAsync(ct)).Agents.Any(agent => agent.Id == _agentId))
        {
            return Fail<T>(ToolError.Codes.PermissionDenied,
                $"Built apps are made by the household's own agents, and this turn's agent ('{_agentId}') is not one of "
                + "them: a person's registered agent cannot build or change an app.",
                "Ask one of the household's own agents to build the app.");
        }

        return AppManifest.Parse(manifest) is AppManifestParse.Refused { Problems: var problems }
            ? Invalid<T>($"{AppManifest.FileName} was not kept; it breaks these rules:\n- {string.Join("\n- ", problems)}")
            : null;
    }

    // A shared app is the household's to stop sharing before it is anyone's to delete (apps.md).
    private async Task<FsResult<T>?> SharedRefusalAsync<T>(BuiltApp app, CancellationToken ct) where T : class
    {
        if (_household is null)
        {
            return Nobody<T>();
        }

        return await AppSharing.OfAsync(_household, app, ct) switch
        {
            AppSharing.Read { SharedAs: null } => null,
            AppSharing.Read { SharedAs: { } space } => Fail<T>(ToolError.Codes.PermissionDenied,
                $"The app {app.Slug} is the household's space '{space.Name}', so it is not deleted while it is shared.",
                $"Ask an owner of the household to remove the space '{space.Name}' on the spaces page first; then it can be deleted."),
            AppSharing.Unreadable => Fail<T>(ToolError.Codes.TransientDependency,
                $"Whether the household shares the app {app.Slug} as a space could not be checked just now, so it was not deleted.",
                "Try again in a moment."),
            // Refused is closed, as an origin is to anyone but the author: asking again changes nothing.
            _ => Fail<T>(ToolError.Codes.PermissionDenied,
                $"The accounts service would not tell this server whether the household shares the app {app.Slug} as a space, "
                + "so it was not deleted.",
                "Tell the person; the household's operator has to look at why the apps server's word is refused.")
        };
    }

    private async Task<FsResult<T>?> OverQuotaAsync<T>(BuiltApp app, long added, long replaced, CancellationToken ct) where T : class =>
        await LimitOfAsync(app, ct) is var limit && store.SizeOf(app) - replaced + added > limit
            ? Quota<T>("bytes per repository", limit,
                "Remove what the app no longer needs (old build output, large images) before adding more; or, once the app "
                + "is published, ask an owner of the household to raise its storage limit on the apps page.")
            : null;

    // Read once per call: a chunked write checks every chunk, and an accounts service slow to answer would
    // otherwise cost its timeout each time.
    private async Task<long> LimitOfAsync(BuiltApp app, CancellationToken ct)
    {
        if (_limits.TryGetValue(app.Id, out var known))
        {
            return known;
        }

        var limit = await limits.BytesOfAsync(app, _household, ct);
        _limits[app.Id] = limit;
        return limit;
    }

    internal static FsResult<T> Quota<T>(string limit, long value, string hint) where T : class =>
        Fail<T>(ToolError.Codes.PermissionDenied, $"Refused: the limit of {limit} is {value}, and this would pass it.", hint);

    private static FsResult<T>? WriteRefusal<T>(AppNode.Entry entry) where T : class
    {
        if (IsUnder(entry.Relative, "node_modules"))
        {
            return NodeModules<T>();
        }

        if (IsUnder(entry.Relative, ".git"))
        {
            return Fail<T>(ToolError.Codes.PermissionDenied,
                "Nothing named .git is written into an app: its history is the apps server's, kept outside the working tree.",
                $"./{AppActions.History} lists the app's commits.");
        }

        var top = entry.Relative.Split('/')[0];
        return Reserved.Contains(top)
            ? Fail<T>(ToolError.Codes.PermissionDenied,
                $"'{top}' at an app's root is the apps server's own, never a file of the app's.")
            : null;
    }

    private static FsResult<T> NodeModules<T>() where T : class =>
        Fail<T>(ToolError.Codes.PermissionDenied,
            "Writes under node_modules/ are refused: a dependency tree never enters an app's repository.",
            "The app's source stays here and its dependencies in the sandbox: there `app-build <slug>` builds a copy of the app "
            + "and brings back only the build (such as dist/), which app.json names as its root. Without a sandbox, write static files.");

    private static bool IsUnder(string relative, string segment) =>
        relative.Split('/').Contains(segment, StringComparer.Ordinal);

    private static FsResult<T> NoSuchApp<T>(string slug) where T : class =>
        Fail<T>(ToolError.Codes.NotFound, $"The person has no app '{slug}'.",
            $"Create it by writing /apps/{slug}/{AppManifest.FileName} first.");

    private const string ForNobody =
        "This call acts for nobody, so it has no apps: /apps answers for the person whose turn it is.";

    private static FsResult<T> Nobody<T>() where T : class => Fail<T>(ToolError.Codes.PermissionDenied, ForNobody);
}