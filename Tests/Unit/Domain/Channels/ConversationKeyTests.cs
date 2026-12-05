using Domain.Channels;
using Domain.DTOs.Channel;
using Shouldly;

namespace Tests.Unit.Domain.Channels;

public class ConversationKeyTests
{
    private static string Segment(string agentId, string conversationId) =>
        ConversationKey.TryOf(agentId, conversationId).ShouldNotBeNull().Segment;

    [Fact]
    public void TwoConversations_ThatTheUploadDirectorySpellsAlike_HaveKeysOfTheirOwn() =>
        Segment("jonas", "7:42").ShouldNotBe(Segment("jonas", "7-42"));

    [Fact]
    public void TheAgentAndTheConversation_AreToldApart_WhereverTheColonFalls() =>
        Segment("a:b", "c").ShouldNotBe(Segment("a", "b:c"));

    [Theory]
    [InlineData("jonas", "7:42")]
    [InlineData("jonas", "../../etc")]
    [InlineData("..", "..")]
    [InlineData("a/b", "c\\d")]
    [InlineData("jonas", "hilo ñ 日本")]
    [InlineData("jonas", "a_b.c")]
    [InlineData("-rf", "x")]
    public void AKey_IsOnePlainPathSegment(string agentId, string conversationId) =>
        Segment(agentId, conversationId).ShouldMatch("^[A-Za-z0-9_][A-Za-z0-9_.-]*$");

    [Fact]
    public void AKey_ReadsAsTheConversation_WhereItsCharactersArePlain() =>
        Segment("jonas", "7:42").ShouldBe("jonas.7_003a42");

    [Theory]
    [InlineData("", "7:42")]
    [InlineData("jonas", "")]
    public void ACallNamingNoAgentOrNoConversation_HasNoKey(string agentId, string conversationId) =>
        ConversationKey.TryOf(agentId, conversationId).ShouldBeNull();

    [Fact]
    public void AConversationTooLongToNameADirectory_HasNoKey() =>
        ConversationKey.TryOf("jonas", new string('x', 300)).ShouldBeNull();

    // The sandbox names what it keeps by key, and the agent has to know whose conversation each is
    // to ask whether it still exists: a key reads back as exactly the conversation it was made of.
    [Theory]
    [InlineData("jonas", "7:42")]
    [InlineData("jonas", "7-42")]
    [InlineData("-lead", "sched-9-1")]
    [InlineData("jo.nas", "a_b.c d/é")]
    public void AKey_ReadsBackAsTheConversationItWasMadeOf(string agentId, string conversationId)
    {
        var key = ConversationKey.TryOf(agentId, conversationId)!;

        var read = ConversationKey.TryRead(key.Segment);

        read.ShouldBe(key);
        read!.Conversation.ShouldBe(new ConversationRef(agentId, conversationId));
    }

    // A name in the sandbox's directory that no conversation spells is not one, whatever it decodes
    // to: a directory somebody made by hand, a path, a spelling the key never produces.
    [Theory]
    [InlineData("")]
    [InlineData("jonas")]
    [InlineData("jonas.7.42")]
    [InlineData("../etc")]
    [InlineData("jonas.7:42")]
    [InlineData("jonas.7_003A42")]
    [InlineData("jonas.7_0041")]
    [InlineData("jonas._zzzz")]
    public void ANameNoConversationSpells_IsNoKey(string name) =>
        ConversationKey.TryRead(name).ShouldBeNull();

    [Fact]
    public void TwoKeysOfOneConversation_AreEqual() =>
        ConversationKey.TryOf("jonas", "7:42").ShouldBe(ConversationKey.TryOf("jonas", "7:42"));
}