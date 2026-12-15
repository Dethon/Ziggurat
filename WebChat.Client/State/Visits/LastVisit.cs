using System.Text.Json;
using System.Text.Json.Serialization;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using WebChat.Client.Models;

namespace WebChat.Client.State.Visits;

// What the page showed of a space when it was last open, kept on the device so the app opened again
// draws it at once and the hub's answers then replace it. The rows are the hub's own (TopicMetadata),
// so nothing here is dated by the browser.
public sealed record LastVisit(
    int Version,
    SignedInPerson Person,
    string Slug,
    string SpaceName,
    string AccentColor,
    string? DefaultAgent,
    IReadOnlyList<SwitcherEntry> Switcher,
    IReadOnlyList<AgentCatalogEntry> Agents,
    string SelectedAgentId,
    TopicFilter Filter,
    IReadOnlyList<TopicMetadata> Topics,
    string? OpenTopicId)
{
    // Raised whenever a kept shape stops meaning what it did: the service worker hands a new client
    // the old client's data after every deploy, and one it cannot trust it does not draw.
    public const int CurrentVersion = 1;

    public static string KeyOf(string slug) => $"visit:{slug}";
}

// A conversation as the page last drew it.
public sealed record KeptConversation(int Version, string TopicId, IReadOnlyList<ChatMessageModel> Messages)
{
    public static string KeyOf(string topicId) => $"conversation:{topicId}";
}

// The page was hidden: on a phone, the last moment it is promised before it may be gone.
public record PageHidden : IAction;

// The page is being looked at again: a tab come back to, or a phone's app brought to the front.
public record PageVisible : IAction;

// The page was opened where nobody is looking (a tab opened behind another). Not PageHidden: nothing of
// a visit has been drawn yet for the device to keep.
public record PageOpenedHidden : IAction;

// The last visit drawn before the hub has answered anything. One action the stores reduce themselves,
// not the actions a live load dispatches: those have handlers that call the hub, write the person's
// picks and say when the hub cannot be reached, none of which a page reading its own storage has done.
public record LastVisitRestored(LastVisit Visit, KeptConversation? Open) : IAction;

// A conversation opened before the hub could be asked for it, drawn as it was last kept.
public record ConversationRestored(string TopicId, IReadOnlyList<ChatMessageModel> Messages) : IAction;

// Source-generated: the client is trimmed when published, and a shape only a serializer constructs is
// one the trimmer may take the constructor of.
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(LastVisit))]
[JsonSerializable(typeof(KeptConversation))]
public sealed partial class LastVisitJsonContext : JsonSerializerContext;

public static class LastVisitJson
{
    public static string Write(LastVisit visit) => JsonSerializer.Serialize(visit, LastVisitJsonContext.Default.LastVisit);

    public static string Write(KeptConversation kept) =>
        JsonSerializer.Serialize(kept, LastVisitJsonContext.Default.KeptConversation);

    // Null for nothing kept and for anything this client does not read as its own: another version's,
    // or bytes that are no longer the shape.
    public static LastVisit? ReadVisit(string? json) =>
        Read(json, LastVisitJsonContext.Default.LastVisit) is { Version: LastVisit.CurrentVersion } visit ? visit : null;

    public static KeptConversation? ReadConversation(string? json) =>
        Read(json, LastVisitJsonContext.Default.KeptConversation) is { Version: LastVisit.CurrentVersion } kept ? kept : null;

    private static T? Read<T>(string? json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> shape) where T : class
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(json, shape);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}