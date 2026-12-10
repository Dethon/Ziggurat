using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs;
using Domain.Extensions;
using Domain.Memory;
using Domain.Prompts;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Memory;

public class RecallBlockTests
{
    private const string Marker = "[Memory context]";

    // The importance is interpolated with the same format the block uses, so the expected
    // strings pin the shape and the format specifier without pinning a decimal separator.
    private static MemorySearchResult Memory(string content, MemoryCategory category, double importance) =>
        new(new MemoryEntry
        {
            Id = "m1",
            UserId = "u1",
            Category = category,
            Content = content,
            Importance = importance,
            Confidence = 0.9,
            CreatedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            LastAccessedAt = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero)
        }, 0.95);

    [Fact]
    public void Render_WithMemoriesAndNoProfile_ListsEachMemory()
    {
        var context = new MemoryContext(
        [
            Memory("prefers tea over coffee", MemoryCategory.Preference, 0.9),
            Memory("works at Contoso", MemoryCategory.Fact, 0.8)
        ], null);

        var block = RecallBlock.Render(context);

        block.ShouldBe(string.Join(Environment.NewLine,
            "[Memory context]",
            $"- [m1] prefers tea over coffee (preference, importance: {0.9:F1})",
            $"- [m1] works at Contoso (fact, importance: {0.8:F1})",
            RecallBlock.ExpiryCheck,
            "[End memory context]") + Environment.NewLine);
    }

    [Fact]
    public void Render_WithProfile_AppendsTheProfileLine()
    {
        var context = new MemoryContext(
            [Memory("prefers tea over coffee", MemoryCategory.Preference, 0.9)],
            new PersonalityProfile
            {
                UserId = "u1",
                Summary = "Brief communicator",
                LastUpdated = new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero)
            });

        var block = RecallBlock.Render(context);

        block.ShouldBe(string.Join(Environment.NewLine,
            "[Memory context]",
            $"- [m1] prefers tea over coffee (preference, importance: {0.9:F1})",
            "[User profile: Brief communicator]",
            RecallBlock.ExpiryCheck,
            "[End memory context]") + Environment.NewLine);
    }

    // The line rides every turn that recalled anything, and most of those finish nothing. Worded as
    // "any fact above this message has just finished or made false: memory_forget it", it read as a
    // statement about the facts: a local Qwen deleted a trip in preparation on a question about basil,
    // six runs in six, and hosted models argued their way out of it in their reasoning. It opens on its
    // condition and says what holds when the condition does not.
    [Fact]
    public void TheExpiryCheck_IsACondition_ThatLeavesTheFactsAloneOtherwise()
    {
        RecallBlock.ExpiryCheck.ShouldStartWith("[Only when the message below says ");
        RecallBlock.ExpiryCheck.ShouldEndWith("Otherwise leave every fact alone]");
    }

    // Nothing listed is nothing to expire: an empty block carries no instruction.
    [Fact]
    public void Render_WithNoMemories_CarriesNoExpiryCheck()
    {
        var block = RecallBlock.Render(new MemoryContext([], null));

        block.ShouldNotContain("memory_forget");
    }

    [Fact]
    public void Render_UsesTheMarkerTheMemorySystemPromptNames()
    {
        // The agent's system prompt tells the model to look for this block by name. Renaming
        // one side and not the other leaves the model hunting for a block that never arrives.
        var block = RecallBlock.Render(new MemoryContext([], null));

        block.ShouldContain(Marker);
        MemoryPrompts.FeatureSystemPrompt.ShouldContain(Marker);
    }

    [Fact]
    public void Render_AfterAJsonRoundTrip_IsByteIdenticalToRenderingTheOriginal()
    {
        // Every request re-renders a block for each historical user turn that carries context,
        // and those contexts come back from Redis as deserialized values. Any drift between the
        // two renderings rewrites the prompt prefix on every turn and costs the prompt cache.
        var context = new MemoryContext(
            [Memory("prefers tea over coffee", MemoryCategory.Preference, 0.9)],
            new PersonalityProfile
            {
                UserId = "u1",
                Summary = "Brief communicator",
                LastUpdated = new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero)
            });

        var message = new ChatMessage(ChatRole.User, "Hello");
        message.SetMemoryContext(context);
        var reloaded = JsonSerializer.Deserialize<ChatMessage>(JsonSerializer.Serialize(message));

        var roundTripped = reloaded!.GetMemoryContext();
        roundTripped.ShouldNotBeNull();
        RecallBlock.Render(roundTripped).ShouldBe(RecallBlock.Render(context));
    }
}