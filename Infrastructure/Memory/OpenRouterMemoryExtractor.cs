using System.Text.Json;
using System.Text.Json.Serialization;
using Domain.Contracts;
using Domain.DTOs;
using Domain.Extensions;
using Domain.Memory;
using Domain.Prompts;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;

namespace Infrastructure.Memory;

public class OpenRouterMemoryExtractor(SideRequests requests, IMemoryStore store) : IMemoryExtractor
{
    private static readonly SideQuestion<ExtractionResponseDto> _question =
        new(MemoryPrompts.ExtractionSystemPrompt, JsonNamingPolicy.CamelCase);

    public async Task<IReadOnlyList<ExtractionCandidate>> ExtractAsync(
        IReadOnlyList<ChatMessage> contextWindow, string userId, string? agentId, ModelPayer payer, CancellationToken ct)
    {
        if (contextWindow.Count == 0)
        {
            return [];
        }

        var profile = await store.GetProfileAsync(userId, ct);
        var renderedWindow = ExtractionWindow.Render(contextWindow);

        var userPrompt = profile is not null
            ? $"Existing user profile:\n{profile.Summary}\n\nConversation window:\n{renderedWindow}"
            : $"Conversation window:\n{renderedWindow}";

        // The model is told whose words it reads, as it is in a turn.
        var userMessage = new ChatMessage(ChatRole.User, userPrompt);
        userMessage.SetSenderId(userId);

        var answer = await requests.AskAsync(new SideAsker(payer, userId, agentId), _question, userMessage, ct);

        // A model that leaves a field off one candidate must not cost us the whole batch, so an
        // incomplete candidate is dropped or defaulted here rather than failing the parse.
        return answer.Candidates?
            .Where(c => !string.IsNullOrWhiteSpace(c.Content))
            .Select(c => new ExtractionCandidate(
                c.Content!,
                c.Category ?? MemoryCategory.Fact,
                Math.Clamp(c.Importance, 0, 1),
                Math.Clamp(c.Confidence, 0, 1),
                c.Tags ?? [],
                c.Context))
            .ToList() ?? [];
    }

    private sealed record ExtractionResponseDto
    {
        public List<ExtractionCandidateDto>? Candidates { get; init; }
    }

    private sealed record ExtractionCandidateDto
    {
        [JsonRequired] public string? Content { get; init; }
        [JsonRequired] public MemoryCategory? Category { get; init; }
        public double Importance { get; init; }
        public double Confidence { get; init; }
        public IReadOnlyList<string>? Tags { get; init; }
        public string? Context { get; init; }
    }
}