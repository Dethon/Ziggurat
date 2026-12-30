using Microsoft.AspNetCore.Components;
using WebChat.Client.Components;

namespace WebChat.Client.Layout;

public sealed record AdminAreaPage(string Path, string Label, IconGlyph Icon);

public sealed record AdminAreaGroup(string Label, IReadOnlyList<AdminAreaPage> Pages);

// The household's admin area: its pages, in the order its menu lists them. Each is two segments
// under /admin, so none takes a space's slug, which the chat's /{Slug} reads off the first segment.
public static class AdminArea
{
    public const string Settings = "/admin/settings";
    public const string Keys = "/admin/keys";
    public const string Agents = "/admin/agents";
    public const string Members = "/admin/members";
    public const string Features = "/admin/features";
    public const string Spaces = "/admin/spaces";
    public const string Apps = "/admin/apps";
    public const string Servers = "/admin/servers";
    public const string Usage = "/admin/usage";

    public const string Home = Settings;

    // Who and where, what the agents are and do, and what they reach. What the household is told elsewhere ("on the
    // Keys page") names a page by its label here.
    public static IReadOnlyList<AdminAreaGroup> Groups { get; } =
    [
        new("Household",
        [
            new(Settings, "General", Icons.HouseStroked), new(Members, "Members", Icons.PeopleStroked),
            new(Spaces, "Spaces", Icons.Layers), new(Usage, "Usage", Icons.Bars)
        ]),
        new("Assistants",
        [
            new(Agents, "Agents", Icons.Sparkles), new(Features, "Features", Icons.Switch), new(Apps, "Apps", Icons.AppsStroked)
        ]),
        new("Connections", [new(Keys, "Keys", Icons.Key), new(Servers, "Servers", Icons.Server)])
    ];

    public static IReadOnlyList<AdminAreaPage> Pages { get; } = [.. Groups.SelectMany(group => group.Pages)];

    // Whether the page showing is one of the area's own.
    public static bool Contains(NavigationManager navigation) =>
        navigation.ToBaseRelativePath(navigation.Uri).StartsWith("admin/", StringComparison.Ordinal);

    public static AdminAreaPage? Showing(NavigationManager navigation) =>
        Pages.FirstOrDefault(page => new Uri(navigation.Uri).AbsolutePath == page.Path);

    // Into the admin area and back out by a full load, never an in-app navigation: the chat page
    // starts its live connection once per load, and coming back to it in-app — the browser's back
    // button included — would start it a second time.
    public static void Enter(NavigationManager navigation, string path) => navigation.NavigateTo(path, forceLoad: true);

    public static void BackToChat(NavigationManager navigation) => navigation.NavigateTo("/", forceLoad: true);
}