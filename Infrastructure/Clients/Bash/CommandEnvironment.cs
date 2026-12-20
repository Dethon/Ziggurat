namespace Infrastructure.Clients.Bash;

// What a sandbox command is allowed to know about the process that started it. The server's
// environment holds the deployment's MCP secret (and once held its whole secrets file, which
// compose no longer hands this container), and a child inherits its parent's environment by
// default, so without this a command could print it. The list is an allowlist on purpose: a
// secret that reaches the server's environment later is excluded without anyone remembering to
// exclude it.
public static class CommandEnvironment
{
    public const string DefaultPath = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";

    // HOME is not inherited: it is the workspace the mount publishes, so a command's ~ is its
    // conversation's own and not whatever home the server's own uid happens to have.
    private static readonly string[] _inherited = ["PATH", "TZ", "LANG", "LANGUAGE", "LC_ALL"];

    // What a command downloads to use again is kept where every conversation finds it, so a
    // household fetches a wheel or a speech model once: pip, uv, Hugging Face, Playwright and
    // corepack all keep theirs under XDG_CACHE_HOME, and npm, which does not, is told by name.
    private const string Caches = "XDG_CACHE_HOME";
    private const string NpmCache = "npm_config_cache";

    // ~ is the conversation's workspace, so the home every conversation shares is told by name: where a
    // tool the image ships keeps what a later conversation must find (app-build's copy of an app).
    public const string SharedHome = "SHARED_HOME";

    public static IReadOnlySet<string> Names { get; } =
        new HashSet<string>(["HOME", SharedHome, Caches, NpmCache, .. _inherited], StringComparer.Ordinal);

    // `home` is the workspace as a command finds it; `shared` the home every conversation has.
    public static IReadOnlyDictionary<string, string> Minimal(string home, string shared, Func<string, string?> server)
    {
        var environment = _inherited
            .Select(name => (Name: name, Value: server(name)))
            .Where(v => !string.IsNullOrEmpty(v.Value))
            .ToDictionary(v => v.Name, v => v.Value!, StringComparer.Ordinal);
        environment["HOME"] = home;
        environment[SharedHome] = shared;
        environment[Caches] = $"{shared}/.cache";
        environment[NpmCache] = $"{shared}/.npm";
        environment.TryAdd("PATH", DefaultPath);
        return environment;
    }
}