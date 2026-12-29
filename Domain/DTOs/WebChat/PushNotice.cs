namespace Domain.DTOs.WebChat;

// What a push says and where a tap on it leads. Url is the space's page, which the service worker
// also compares with the page on screen to stay quiet there; Topic names the conversation a reply
// finished in, so a tap opens it rather than whatever the app had open before. Reply says it tells of a
// reply that finished: a phone takes that one away once its conversation is read on any device, where an
// ask's waits for its answer. HeldFor says how long it is worth hearing: a phone that cannot be reached for
// that long is never told. Null for news that keeps. AlertId is that of an alert ringing now, on every page of
// WebChat whatever the space: a later push of the same one takes the place of the earlier, and sounds again.
public sealed record PushNotice(
    string Title, string Body, string Url, PushTopic? Topic = null, bool Reply = false, TimeSpan? HeldFor = null,
    string? AlertId = null);

// A topic is listed per agent, so the app needs both to find it. One in a side chat names the topic it was opened
// beside, which is where it is shown, and itself apart.
public sealed record PushTopic(string AgentId, string TopicId, string? SideTopicId = null)
{
    // topic: the one held under that id, where one is.
    public static PushTopic Of(string agentId, string topicId, TopicMetadata? topic) =>
        topic?.SideOf is { } beside ? new PushTopic(agentId, beside.TopicId, topicId) : new PushTopic(agentId, topicId);
}