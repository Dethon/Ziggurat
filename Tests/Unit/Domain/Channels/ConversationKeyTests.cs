using Domain.Channels;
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

    [Fact]
    public void TwoKeysOfOneConversation_AreEqual() =>
        ConversationKey.TryOf("jonas", "7:42").ShouldBe(ConversationKey.TryOf("jonas", "7:42"));
}