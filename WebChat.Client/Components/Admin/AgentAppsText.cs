using Domain.DTOs.Admin;

namespace WebChat.Client.Components.Admin;

// What an owner removing an agent is told of the apps it built. Null where it built none.
public static class AgentAppsText
{
    private const string Why = "will stop reading and writing: an app cannot be moved to another agent.";

    public static string? Of(AdminAgentApps apps) => apps.Names switch
    {
        null => $"The apps it built could not be looked up just now. Any there are {Why}",
        [] => null,
        [var only] => $"The app it built, {only}, {Why}",
        var names => $"The apps it built, {string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}, {Why}"
    };
}