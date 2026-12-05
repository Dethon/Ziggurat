using Shouldly;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.Messages;

namespace Tests.Unit.WebChat.Client.State;

public class MessagesStoreTests : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly MessagesStore _store;

    public MessagesStoreTests()
    {
        _dispatcher = new Dispatcher();
        _store = new MessagesStore(_dispatcher);
    }

    public void Dispose() => _store.Dispose();

    [Fact]
    public void AddMessage_AppendsToExistingMessages()
    {
        // Arrange
        var initialMessages = new List<ChatMessageModel>
        {
            new() { Role = "user", Content = "Hello" }
        };
        _dispatcher.Dispatch(new MessagesLoaded("topic-1", initialMessages));

        // Act
        _dispatcher.Dispatch(new AddMessage("topic-1", new ChatMessageModel { Role = "assistant", Content = "Hi" }));

        // Assert
        var messages = _store.State.MessagesByTopic["topic-1"];
        messages.Count.ShouldBe(2);
        messages[1].Role.ShouldBe("assistant");
        messages[1].Content.ShouldBe("Hi");
    }

    [Fact]
    public void ClearMessages_ClearsAllStateForTopic()
    {
        // Arrange
        var messages = new List<ChatMessageModel>
        {
            new() { Role = "assistant", Content = "Test", MessageId = "msg-1" }
        };
        _dispatcher.Dispatch(new MessagesLoaded("topic-1", messages));
        _store.State.FinalizedMessageIdsByTopic.ContainsKey("topic-1").ShouldBeTrue();
        _store.State.LoadedTopics.Contains("topic-1").ShouldBeTrue();

        // Act
        _dispatcher.Dispatch(new ClearMessages("topic-1"));

        // Assert
        _store.State.MessagesByTopic.ContainsKey("topic-1").ShouldBeFalse();
        _store.State.FinalizedMessageIdsByTopic.ContainsKey("topic-1").ShouldBeFalse();
        _store.State.LoadedTopics.Contains("topic-1").ShouldBeFalse();
    }

    [Fact]
    public void ClearAllMessages_RemovesAllTopicMessages()
    {
        // Arrange
        _dispatcher.Dispatch(new MessagesLoaded("topic-1", [new ChatMessageModel { Content = "msg1" }]));
        _dispatcher.Dispatch(new MessagesLoaded("topic-2", [new ChatMessageModel { Content = "msg2" }]));

        // Act
        _dispatcher.Dispatch(new ClearAllMessages());

        // Assert
        _store.State.MessagesByTopic.ShouldBeEmpty();
        _store.State.LoadedTopics.ShouldBeEmpty();
        _store.State.FinalizedMessageIdsByTopic.ShouldBeEmpty();
    }

    [Fact]
    public void RemoveTrailingErrors_PreservesNonTrailingErrors()
    {
        // Arrange
        var messages = new List<ChatMessageModel>
        {
            new() { Role = "assistant", Content = "Earlier error", IsError = true },
            new() { Role = "user", Content = "Hello" },
            new() { Role = "assistant", Content = "Trailing error", IsError = true }
        };
        _dispatcher.Dispatch(new MessagesLoaded("topic-1", messages));

        // Act
        _dispatcher.Dispatch(new RemoveTrailingErrors("topic-1"));

        // Assert
        var remaining = _store.State.MessagesByTopic["topic-1"];
        remaining.Count.ShouldBe(2);
        remaining[0].Content.ShouldBe("Earlier error");
        remaining[1].Content.ShouldBe("Hello");
    }

    [Fact]
    public void RemoveTrailingErrors_RemovesAllMessagesWhenAllAreErrors()
    {
        // Arrange
        var messages = new List<ChatMessageModel>
        {
            new() { Role = "assistant", Content = "Error 1", IsError = true },
            new() { Role = "assistant", Content = "Error 2", IsError = true }
        };
        _dispatcher.Dispatch(new MessagesLoaded("topic-1", messages));

        // Act
        _dispatcher.Dispatch(new RemoveTrailingErrors("topic-1"));

        // Assert
        var remaining = _store.State.MessagesByTopic["topic-1"];
        remaining.Count.ShouldBe(0);
    }
}