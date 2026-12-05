using System.Text.Json.Serialization;
using Domain.Channels;
using Domain.DTOs.Channel;
using JetBrains.Annotations;

namespace McpServerHomeAssistant.Services;

// What the home posts when a prompt effect fires: the watch's identity and delivery, rendered into
// the automation when it was written, and the firing facts Home Assistant knows at fire time.
[PublicAPI]
public sealed record WatchFiredRequest
{
    public string? WatchId { get; init; }
    public string? Name { get; init; }
    public string? AgentId { get; init; }
    public string? Prompt { get; init; }

    // Which of the watch's prompts the home rendered into Prompt, a literal in the automation; absent
    // from an automation written before fires said it.
    public int? PromptIndex { get; init; }
    public IReadOnlyList<string>? DeliverTo { get; init; }
    public string? UserId { get; init; }
    public string? EntityId { get; init; }
    public string? FriendlyName { get; init; }
    public string? FromState { get; init; }
    public string? ToState { get; init; }
    public string? Description { get; init; }

    // Home Assistant's `now().isoformat()`, kept as its string: the home's zone is in it.
    [JsonPropertyName("firedAt")]
    public string? FiredAt { get; init; }
}

public static class WatchFire
{
    public const string ConversationPrefix = "watch";
    public const string Sender = ServiceSenders.Watch;

    // What the payload must carry for a fire to be a prompt in front of an agent; the rest is the
    // firing facts, and a template trigger legitimately carries none.
    public static string? Malformed(WatchFiredRequest request) =>
        string.IsNullOrWhiteSpace(request.WatchId) ? "watchId is required"
        : string.IsNullOrWhiteSpace(request.AgentId) ? "agentId is required"
        : string.IsNullOrWhiteSpace(request.Prompt) ? "prompt is required"
        : null;

    // One notification through the shared fire planning, so a watch's fire and a schedule's cannot
    // drift in how deliverTo becomes reply targets. What the fire asks is the watch's own prompt as the
    // home keeps it (`written`), when the server could read it — the words the delegation covers —
    // and what the home posted is its report beside it: what fired, so "look into it" is enough of a
    // prompt, and the prompt as it rendered it. Anything holding the announce token can post, so none
    // of that is ever what is asked as the person. With no prompt of the watch's own to run — the home
    // could not be asked, or the post names none — the rendered prompt is asked, with no delegation.
    // `writtenIn` is the stored watch's, like the delegation: where its fires work is never the post's
    // to say.
    public static ChannelMessageNotification Compose(
        WatchFiredRequest request, IReadOnlyList<string> defaultDeliverTo, DateTimeOffset now,
        string? written = null, FireDelegation? delegation = null, ConversationRef? writtenIn = null)
    {
        var name = request.Name ?? request.WatchId!;
        var rendered = written is not null && written != request.Prompt
            ? $"\nThe prompt as the home rendered it: {request.Prompt}"
            : "";
        return FirePlanning.Compose(new Fire(
            FirePlanning.ConversationId(ConversationPrefix, request.WatchId!, now),
            Sender,
            written ?? request.Prompt!,
            request.AgentId!,
            request.DeliverTo,
            request.UserId,
            new MessageOrigin(MessageOriginKind.Watch, null, WatchId: request.WatchId, Title: name, WrittenIn: writtenIn),
            now,
            Delegation: written is null ? null : delegation,
            Report: FirstLine(request, name) + rendered), defaultDeliverTo);
    }

    private static string FirstLine(WatchFiredRequest request, string name)
    {
        var subject = request.FriendlyName is { Length: > 0 } friendly && request.EntityId is { Length: > 0 } entity
            ? $"{friendly} ({entity})"
            : request.FriendlyName ?? request.EntityId ?? request.Description ?? "the home";
        var transition = (request.FromState, request.ToState) switch
        {
            ({ Length: > 0 } from, { Length: > 0 } to) => $" went from {from} to {to}",
            (_, { Length: > 0 } to) => $" is now {to}",
            _ => " changed"
        };
        var when = request.FiredAt is { Length: > 0 } at ? $" at {at}" : "";
        return $"[watch \"{name}\" fired] {subject}{transition}{when}.";
    }
}