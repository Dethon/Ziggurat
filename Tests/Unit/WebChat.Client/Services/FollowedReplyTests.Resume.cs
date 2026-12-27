using Domain.DTOs.WebChat;
using Shouldly;
using WebChat.Client.Models;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Streaming;

namespace Tests.Unit.WebChat.Client.Services;

public sealed partial class FollowedReplyTests
{
    // A resumed wire opens with the people's messages already drawn from the stream's state; taking one as
    // new split the reply (a phone opening a topic mid-reply lost its first 3,000 characters).
    [Fact]
    public async Task AMessageThePageShowsAlready_LeavesTheReplyWhole()
    {
        var topic = CreateTopic();
        var asked = new ChatMessageModel { Role = "user", Content = "Cuéntame la historia del gazpacho.", SenderId = "ana" };
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, [asked]));

        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Content = asked.Content, UserMessage = new UserMessageInfo("ana", null, "Ana", "desktop-send") },
            new ChatStreamMessage { Content = " y siguió.", MessageId = "msg-1" },
            new ChatStreamMessage { IsComplete = true, MessageId = "msg-1" });

        await ResumeAndDrainAsync(
            topic, Resumed(topic, new ChatStreamMessage { Content = "Empezó en Al-Ándalus", MessageId = "msg-1" }));

        MessagesFor(topic.TopicId).Select(m => (m.Role, m.Content)).ShouldBe(
            [("user", asked.Content), ("assistant", "Empezó en Al-Ándalus y siguió.")]);
    }

    // The history can bring a reply before the wire does: the read naming a stopped turn asks again while
    // the turn after it runs, and a wire takes a round trip to open. Its bubble is whole then, and what the
    // wire says of it again adds nothing ("You answered: YesYou answered: Yes").
    [Fact]
    public async Task AReplyTheHistoryBroughtFirst_IsSaidOnce()
    {
        var topic = CreateTopic();
        var call = new ToolCallStep { CallId = "c1", Name = "ask" };
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId,
        [
            new ChatMessageModel { Role = "user", Content = "Ask me.", EntryId = "e1" },
            new ChatMessageModel { Role = "assistant", MessageId = "m1", Tools = [call] }
        ]));
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage(null, "user", "Ask me.", null, null, EntryId: "e1"),
            new ChatHistoryMessage("m2", "assistant", "You answered: Yes", null, null, EntryId: "e2"));
        await _service.CatchUpWithHistoryAsync(topic);
        _messagingService.EnqueueMessages(
            new ChatStreamMessage { Tools = [call with { Result = "Yes" }], MessageId = "m1" },
            new ChatStreamMessage { Content = "You answered: ", MessageId = "m2" },
            new ChatStreamMessage { Content = "Yes", MessageId = "m2" },
            new ChatStreamMessage { IsComplete = true, MessageId = "m2" });

        await ResumeAndDrainAsync(topic, Resumed(topic));

        MessagesFor(topic.TopicId).Select(m => m.Content).ShouldBe(["Ask me.", "", "You answered: Yes"]);
    }
}