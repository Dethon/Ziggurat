using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using WebChat.Client.Models;
using WebChat.Client.State.Visits;

namespace Tests.Unit.WebChat.Client.Fixtures;

public static class LastVisits
{
    public static readonly SignedInPerson Olga = new("olga", "Olga", null, "home", ["member"]);

    public static readonly AgentCatalogEntry Agent = new("agent-1", "Jonas", null);

    public static LastVisit Of(string? openTopicId, params string[] topicIds) => new(
        LastVisit.CurrentVersion, Olga, SpaceConfig.DefaultSlug, "Home", "#aa5500", null,
        [], [Agent], Agent.Id, TopicFilter.Everyone,
        [.. topicIds.Select((id, i) => Topic(id) with { CreatedAt = DateTimeOffset.UnixEpoch.AddDays(-i) })],
        openTopicId);

    public static LastVisitRestored Restored(string? openTopicId, params string[] topicIds) => new(
        Of(openTopicId, topicIds),
        openTopicId is null ? null : Kept(openTopicId, "kept"));

    public static KeptConversation Kept(string topicId, string content) => new(
        LastVisit.CurrentVersion, topicId,
        [new ChatMessageModel { Role = "assistant", Content = content, MessageId = $"m-{topicId}" }]);

    public static TopicMetadata Topic(string topicId) => new(
        topicId, 10, 20, Agent.Id, $"Topic {topicId}", DateTimeOffset.UnixEpoch, null, SpaceConfig.DefaultSlug,
        null, 0, 0, "olga", "home", false, null);
}