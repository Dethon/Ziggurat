namespace Tests.E2E.Fixtures;

// An image the tests run, as CheckoutImages builds it.
// Name: what the Dockerfiles and compose call it (`<Name>:latest`).
// WatchedDirs: every directory or file the Dockerfile copies in, so that what differs there is built.
// Base: the image it is FROM by its Name, whose source is then this one's too.
// Context: the build's directory, where it is not the repository's root.
internal sealed record E2EImageSpec(
    string Name, string Dockerfile, IReadOnlyList<string> WatchedDirs, E2EImageSpec? Base = null, string Context = "")
{
    // What this checkout's own build of it is called: what a test starts.
    public string ImageName => ImageNameIn(TestHelpers.FindSolutionRoot());

    public string ImageNameIn(string checkout) => $"{CheckoutImages.RepositoryOf(checkout)}{Name}:latest";
}

internal static class E2EImages
{
    // global.json is a file rather than a directory: it pins the SDK band this image resolves,
    // so an edit to it has to rebuild base-sdk and everything layered on it.
    internal static E2EImageSpec BaseSdk { get; } = new(
        "base-sdk", "Dockerfile.base-sdk", ["Domain", "Infrastructure", "Mcp.Hosting", "global.json"]);

    internal static E2EImageSpec McpVault { get; } = OnBaseSdk("mcp-vault", "McpServerVault");

    internal static E2EImageSpec McpWebSearch { get; } = OnBaseSdk("mcp-websearch", "McpServerWebSearch");

    internal static E2EImageSpec McpIdealista { get; } = OnBaseSdk("mcp-idealista", "McpServerIdealista");

    internal static E2EImageSpec McpHomeAssistant { get; } = OnBaseSdk("mcp-homeassistant", "McpServerHomeAssistant");

    internal static E2EImageSpec ChannelSignalR { get; } = OnBaseSdk("mcp-channel-signalr", "McpChannelSignalR");

    // The only image whose contents a test asserts on rather than merely runs: the mount-point
    // alias and the root launcher (sandbox-runtime/) are baked in here and nowhere else, so no
    // in-process fixture can see them.
    internal static E2EImageSpec McpSandbox { get; } = OnBaseSdk("mcp-sandbox", "McpServerSandbox", "sandbox-runtime");

    internal static E2EImageSpec Agent { get; } = OnBaseSdk("agent", "Agent");

    internal static E2EImageSpec WebUi { get; } = OnBaseSdk("webui", "WebChat", "WebChat.Client");

    internal static E2EImageSpec Observability { get; } = OnBaseSdk("observability", "Observability", "Dashboard.Client");

    // Her app is built into this image from Sugary.Client by a node stage, so an edit to the app
    // has to rebuild it as an edit to the server does.
    internal static E2EImageSpec McpSugary { get; } = OnBaseSdk("mcp-sugary", "McpServerSugary", "Mcp.Tables", "Sugary.Client");

    // The apps server, which WebChat's space switcher lists a person's apps from and whose origins the
    // app spaces collection opens.
    internal static E2EImageSpec McpApps { get; } = OnBaseSdk("mcp-apps", "McpServerApps");

    // Its pages are set in the chat's own type (PageFonts).
    internal static E2EImageSpec Accounts { get; } = OnBaseSdk("accounts", "Accounts", "WebChat.Client/wwwroot/fonts");

    // Built from its own directory alone, as compose builds it.
    internal static E2EImageSpec AppsRunner { get; } = new(
        "apps-runner", "DockerCompose/apps-runner/Dockerfile", ["DockerCompose/apps-runner"],
        Context: "DockerCompose/apps-runner");

    internal static IReadOnlyList<E2EImageSpec> All { get; } =
    [
        BaseSdk, McpVault, McpWebSearch, McpIdealista, McpHomeAssistant, McpSandbox, ChannelSignalR, Agent, WebUi,
        Observability, McpSugary, McpApps, Accounts, AppsRunner
    ];

    private static E2EImageSpec OnBaseSdk(string name, string project, params string[] alsoCopied) =>
        new(name, $"{project}/Dockerfile", [project, .. alsoCopied], BaseSdk);
}